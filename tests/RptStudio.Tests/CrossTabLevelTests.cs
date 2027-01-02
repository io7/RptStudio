using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// An invented sales report: region and city as rows, year and quarter as columns, one amount.
// The expected tables below were worked out by hand from Records before the code existed.
public sealed class CrossTabLevelTests
{
    private static readonly TableColumn[] Columns = [
        new("Region", TableColumnType.Text), new("City", TableColumnType.Text),
        new("Year", TableColumnType.Integer), new("Quarter", TableColumnType.Text),
        new("Amount", TableColumnType.Number), new("Channel", TableColumnType.Text)];

    // Ashby has nothing in 2026 Q2, Brook nothing in Q1 and a zero in 2026 Q2, Dale nothing in
    // 2025, and only Cliff sold in 2025 Q4, so 2026 has no Q4 column.
    private static readonly object[][] Records = [
        ["East", "Ashby", 2025, "Q1", 100], ["East", "Ashby", 2025, "Q2", 50],
        ["East", "Ashby", 2026, "Q1", 70], ["East", "Ashby", 2026, "Q1", 30],
        ["East", "Brook", 2025, "Q2", 20], ["East", "Brook", 2026, "Q2", 0],
        ["West", "Cliff", 2025, "Q1", 200], ["West", "Cliff", 2026, "Q2", 40],
        ["West", "Dale", 2026, "Q1", 60], ["West", "Dale", 2026, "Q2", -10],
        ["West", "Cliff", 2025, "Q4", 5]];

    private static readonly string[] ExpectedPreview = [
        "Sales.Region / Sales.City | 2025 / Q1 | 2025 / Q2 | 2025 / Q4 | 2025 / Total | 2026 / Q1 | 2026 / Q2 | 2026 / Total | Total",
        "East / Ashby | 100.00 | 50.00 | 0.00 | 150.00 | 100.00 | 0.00 | 100.00 | 250.00",
        "East / Brook | 0.00 | 20.00 | 0.00 | 20.00 | 0.00 | 0.00 | 0.00 | 20.00",
        "East / Total | 100.00 | 70.00 | 0.00 | 170.00 | 100.00 | 0.00 | 100.00 | 270.00",
        "West / Cliff | 200.00 | 0.00 | 5.00 | 205.00 | 0.00 | 40.00 | 40.00 | 245.00",
        "West / Dale | 0.00 | 0.00 | 0.00 | 0.00 | 60.00 | -10.00 | 50.00 | 50.00",
        "West / Total | 200.00 | 0.00 | 5.00 | 205.00 | 60.00 | 30.00 | 90.00 | 295.00",
        "Total | 300.00 | 70.00 | 5.00 | 375.00 | 160.00 | 30.00 | 190.00 | 565.00"];

    private static JsonElement Data(IEnumerable<object[]> records) => JsonSerializer.SerializeToElement(records.Select(r =>
        new Dictionary<string, object> { ["Region"] = r[0], ["City"] = r[1], ["Year"] = r[2], ["Quarter"] = r[3], ["Amount"] = r[4],
            ["Channel"] = r.Length > 5 ? r[5] : (int)r[4] % 2 == 0 ? "Web" : "Shop" }));

    // The design stream. Each write lays out the compound file afresh, so compare the design itself.
    private static byte[] Design(ReportDocument doc) => NativeReportFixture.Payload(doc.SaveDesign(new()));

    private static int Header(ReportDocument doc) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header");

    private static ReportDocument Insert(string[]? rows = null, string[]? columns = null)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", Columns));
        return ReportDocument.Open(doc.InsertCrossTab(new("", Header(doc), "SalesGrid", 0, 0,
            rows ?? ["Sales.Region", "Sales.City"], columns ?? ["Sales.Year", "Sales.Quarter"], "Sales.Amount")));
    }

    private static LayoutObject Grid(ReportDocument doc) => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);

    private static FormatTarget Expert(ReportDocument doc) => new("", Grid(doc).FormatIndex!.Value) { CrossTabExpert = true };

    private static ReportDocument Change(ReportDocument doc, params (string Key, string Value)[] edits) =>
        ReportDocument.Open(doc.SetObjectFormat(new(Expert(doc), edits.Select(e => new PropertyEdit(e.Key, e.Value)).ToArray())));

    private static string[] Preview(ReportDocument doc, JsonElement data)
    {
        var table = doc.PreviewCrossTab(Grid(doc).Id, data.GetRawText());
        return table.Rows.Select(r => string.Join(" | ", r)).Prepend(string.Join(" | ", table.Headers)).ToArray();
    }

    // The converter leaves out an object that never prints. The report prints without it.
    [Theory]
    [InlineData(true, "Suppress", "true", null, false)]
    [InlineData(true, "Suppress", null, "1 = 1", false)]
    [InlineData(true, "Suppress", "false", null, true)]
    [InlineData(false, "Suppress", "true", null, false)]
    public async Task ASuppressedGridLeavesTheRestOfTheReport(bool besideAField, string key, string? value, string? formula, bool grid)
    {
        var doc = Insert();
        if (besideAField)
            doc = ReportDocument.Open(doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "City", new(0, 0, 3000, 240)) { Binding = "Sales.City" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", Header(doc), "Text", "Title", new(9000, 0, 2000, 240)) { Text = "Heading" }));
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Grid(doc).FormatIndex!.Value) { FormatDialog = true }, [new(key, value, formula)])));
        var printed = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = Data(Records) }));
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        string text = string.Join(" ", pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
        Assert.Contains("Heading", text);
        Assert.Equal(besideAField || grid, text.Contains("Ashby"));
        Assert.Equal(grid, text.Contains("565.00"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AGridInASubreportThatOpensOnDemandPrintsWhenItIsOpened(bool onDemand, bool belowDetails)
    {
        var child = Insert();
        if (belowDetails)
        {
            // The converter leaves out a grid that is alone in the report footer below a Details table, and the print puts it back.
            child = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", Columns));
            int Section(string name) => child.Layout.Sections.ToList().FindIndex(s => s.Name == name);
            child = ReportDocument.Open(child.InsertControl(new("", Section("Details"), "Field", "City", new(0, 0, 3000, 240)) { Binding = "Sales.City" }));
            child = ReportDocument.Open(child.InsertCrossTab(new("", Section("Report footer"), "SalesGrid", 0, 0, ["Sales.Region"], ["Sales.Year"], "Sales.Amount")));
        }
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("Main", [new("id", TableColumnType.Integer)]));
        parent = ReportDocument.Open(parent.InsertControl(new("", Header(parent), "Subreport", "Child", new(0, 0, 9000, 1500)) { Report = child.SaveDesign(new()), ReportName = "Child.rpt" }));
        parent = ReportDocument.Open(parent.InsertControl(new("", parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "Id", new(0, 0, 3000, 240)) { Binding = "Main.id" }));
        var placement = parent.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Subreport");
        byte[] file = onDemand ? parent.SetObjectFormat(new(new("", placement.FormatIndex!.Value), [new("OnDemand", "true")])) : parent.SaveDesign(new());
        var data = JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["Main.id"] = 1 } }, subreports = new { Child = Data(Records) } });
        var printed = await PrintedReport.RenderAsync(file, data);
        if (onDemand) printed = await SubreportPreview.RenderAsync(file, data, [Assert.Single(printed.Links).Target]);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        Assert.Contains("565.00", string.Join(" ", pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text)));
    }

    [Fact]
    public void ANewGridStoresBothLevelsOfEachAxisAndReopens()
    {
        var doc = Insert();
        var obj = Grid(doc);
        var grid = obj.CrossTab!;
        Assert.Equal("SalesGrid", obj.Name);
        Assert.Equal(["Sales.Region", "Sales.City"], grid.Rows.Select(a => a.Field));
        Assert.Equal(["Sales.Year", "Sales.Quarter"], grid.Columns.Select(a => a.Field));
        Assert.Equal("Sum of Sales.Amount", Assert.Single(grid.Measures).Label);
        Assert.True(grid.HasStoredSummaries);
        Assert.Null(grid.SummaryError);
        // One cell for each pairing of a row level (total, region, city) with a column level.
        Assert.Equal(Enumerable.Range(0, 3).SelectMany(r => Enumerable.Range(0, 3).Select(c => (r, c))),
            grid.CellLayouts.Select(c => (c.RowLevel, c.ColumnLevel)));
        Assert.Equal(new CrossTabOptions(true, true, true), grid.Options);
        // Nine summary fields, two row and two column headings, and one total label in each of the six bands.
        var parts = doc.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.GridId == obj.Id).ToArray();
        Assert.Equal(9 + 4, parts.Count(o => o.Kind == "Field"));
        Assert.Equal(6, parts.Count(o => o.Kind == "Text"));
        Assert.All(parts, p => Assert.InRange(p.Bounds.Left + p.Bounds.Width, 0, obj.Bounds.Width));
        // Saving the reopened design changes nothing.
        var saved = ReportDocument.Open(doc.SaveDesign(new()));
        Assert.Equal(grid.Description, Grid(saved).CrossTab!.Description);
    }

    [Fact]
    public void ThePreviewTotalsEveryRegionAndYearOnce()
    {
        Assert.Equal(ExpectedPreview, Preview(Insert(), Data(Records)));
    }

    [Fact]
    public async Task IntegerQuantitiesKeepTheirDatabaseSlotAndProduceNumericTotals()
    {
        var blank = ReportDocument.Open(ReportDocument.CreateFromTable("Stock", [
            new("Depot", TableColumnType.Text), new("Bin", TableColumnType.Text),
            new("Pieces", TableColumnType.Integer), new("Weight", TableColumnType.Number)]));
        Assert.Equal(["Stock.Weight", "Stock.Pieces"], blank.Layout.CrossTabFields!.Numbers);
        var inserted = blank.InsertCrossTab(new("", Header(blank), "", 0, 0, ["Stock.Depot"], ["Stock.Bin"], "Stock.Pieces"));
        var doc = ReportDocument.Open(inserted);
        var grid = Grid(doc).CrossTab!;
        Assert.Null(grid.SummaryError);
        Assert.Equal("Sum of Stock.Pieces", Assert.Single(grid.Measures).Label);
        Assert.Equal(inserted, doc.SaveDesign(new()));

        // The summary body is shared with a group sum. Only the owner follows it in tag 127.
        var entry = Assert.Single(TslvReader.ReadAll(Design(doc)), r => r.Tag == 127);
        var group = NativeGroupRecords.Summary(new("Stock.Pieces", 2) { NativeType = new(4, 4, 4) }, 0, GroupSummaryFunction.Sum);
        Assert.Equal(Assert.Single(TslvReader.ReadAll(group)).Data[..^4], entry.Data[..^4]);

        var data = JsonSerializer.Deserialize<JsonElement>("""
            [{"Depot":"East","Bin":"A","Pieces":8,"Weight":50},
             {"Depot":"East","Bin":"A","Pieces":-3,"Weight":60},
             {"Depot":"East","Bin":"B","Pieces":4,"Weight":70},
             {"Depot":"West","Bin":"A","Pieces":6,"Weight":80}]
            """);
        Assert.Equal(["Stock.Depot | A | B | Total", "East | 5.00 | 4.00 | 9.00", "West | 6.00 | 0.00 | 6.00",
            "Total | 11.00 | 4.00 | 15.00"], Preview(doc, data));
        var printed = await PrintedReport.RenderAsync(inserted, data);
        Assert.Empty(printed.Warnings);
        Assert.Equal(["A B Total", "East 5.00 4.00 9.00", "West 6.00 0.00 6.00", "Total 11.00 4.00 15.00"],
            Lines(printed.Pdf, 1));

        var counted = Change(doc, ("SummarizedField", "Stock.Bin"), ("SummaryCalculation", "Count"));
        var average = Change(counted, ("SummarizedField", "Stock.Pieces"), ("SummaryCalculation", "Average"));
        Assert.Equal("Total | 3.67 | 4.00 | 3.75", Preview(average, data)[^1]);
        var printAverage = await PrintedReport.RenderAsync(average.SaveDesign(new()), data);
        Assert.Empty(printAverage.Warnings);
        Assert.Equal("Total 3.67 4.00 3.75", Lines(printAverage.Pdf, 1)[^1]);
        Assert.Equal(Design(doc), Design(Change(average, ("SummaryCalculation", "Sum"))));
    }

    [Fact]
    public async Task ThePdfPrintsTheSameNumbersAndKeepsEachYearOnOneSheet()
    {
        var doc = Insert();
        var printed = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data(Records));
        Assert.Empty(printed.Warnings);
        Assert.Equal(2, PrintedReport.ReadPage(printed.Pdf, 1).Count);
        // The matrix is wider than the page, so 2026 and the grand total move to a second sheet.
        // Row captions stay on the first. Each year keeps its heading above all of its columns.
        Assert.Equal([
            "2,025.00", "Q1 Q2 Q4 Total",
            "East Ashby 100.00 50.00 0.00 150.00", "Brook 0.00 20.00 0.00 20.00", "Total 100.00 70.00 0.00 170.00",
            "West Cliff 200.00 0.00 5.00 205.00", "Dale 0.00 0.00 0.00 0.00", "Total 200.00 0.00 5.00 205.00",
            "Total 300.00 70.00 5.00 375.00"], Lines(printed.Pdf, 1));
        Assert.Equal([
            "2,026.00 Total", "Q1 Q2 Total",
            "100.00 0.00 100.00 250.00", "0.00 0.00 0.00 20.00", "100.00 0.00 100.00 270.00",
            "0.00 40.00 40.00 245.00", "60.00 -10.00 50.00 50.00", "60.00 30.00 90.00 295.00",
            "160.00 30.00 190.00 565.00"], Lines(printed.Pdf, 2));
    }

    [Fact]
    public async Task SumAndColumnPercentageStayTogetherWhenRebindingAndMovingLevels()
    {
        var blank = ReportDocument.Open(ReportDocument.CreateFromTable("Sales",
            [..Columns, new("Net", TableColumnType.Number)]));
        var single = ReportDocument.Open(blank.InsertCrossTab(new("", Header(blank), "SalesGrid", 0, 0,
            ["Sales.City", "Sales.Region"], ["Sales.Year", "Sales.Quarter"], "Sales.Amount")));
        var paired = Change(single, ("SummaryCalculation", "SumAndColumnPercentage"));
        var updated = Change(paired, ("SummarizedField", "Sales.Net"), ("RowLevel1", "Sales.Region"), ("RowLevel2", "Sales.City"));
        var saved = updated.SaveDesign(new());
        var doc = ReportDocument.Open(saved);
        var grid = Grid(doc).CrossTab!;
        Assert.Null(grid.SummaryError);
        Assert.Equal(["Sum of Sales.Net", "Sum of Sales.Net as a percentage of the column total"], grid.Measures.Select(m => m.Label));
        Assert.Equal(9, grid.CellLayouts.Count);
        Assert.All(grid.CellLayouts, c => Assert.Equal(2, c.SummaryFormats.Count));
        Assert.Equal("SumAndColumnPercentage", doc.InspectFormat(Expert(doc)).Properties.Single(p => p.Key == "SummaryCalculation").Value);
        var data = JsonSerializer.SerializeToElement(new[] {
            new { Region = "East", City = "Ashby", Year = 2025, Quarter = "Q1", Amount = 1, Net = 10 },
            new { Region = "East", City = "Brook", Year = 2025, Quarter = "Q1", Amount = 1, Net = 15 },
            new { Region = "West", City = "Cliff", Year = 2025, Quarter = "Q1", Amount = 1, Net = 75 },
            new { Region = "West", City = "Cliff", Year = 2025, Quarter = "Q2", Amount = 1, Net = 25 }
        });
        string[][] values = [
            ["10.00", "0.00", "10.00", "10.00"], ["10.00%", "0.00%", "8.00%", "8.00%"],
            ["15.00", "0.00", "15.00", "15.00"], ["15.00%", "0.00%", "12.00%", "12.00%"],
            ["25.00", "0.00", "25.00", "25.00"], ["25.00%", "0.00%", "20.00%", "20.00%"],
            ["75.00", "25.00", "100.00", "100.00"], ["75.00%", "100.00%", "80.00%", "80.00%"],
            ["75.00", "25.00", "100.00", "100.00"], ["75.00%", "100.00%", "80.00%", "80.00%"],
            ["100.00", "25.00", "125.00", "125.00"], ["100.00%", "100.00%", "100.00%", "100.00%"]];
        var table = doc.PreviewCrossTab(Grid(doc).Id, data.GetRawText(), null);
        Assert.Equal(values, table.Rows.Select(r => r[2..]).ToArray());
        var printed = await PrintedReport.RenderAsync(saved, data);
        Assert.Empty(printed.Warnings);
        Assert.Equal(values.Select(row => string.Join(" ", row)), Lines(printed.Pdf, 1)[2..].Select(s => string.Join(" ", s.Split(' ')[^4..])));
        var restored = Change(doc, ("SummaryCalculation", "Sum"), ("SummarizedField", "Sales.Amount"),
            ("RowLevel1", "Sales.City"), ("RowLevel2", "Sales.Region"));
        // As with removing a level, the section retains its height. The grid and its field list revert.
        static byte[][] GridRecords(ReportDocument report) => TslvReader.ReadAll(Design(report))
            .Where(r => r.Tag is 111 or 127 or 185 or 215 or 219 or 161 or 249).Select(r => r.Data).ToArray();
        Assert.Equal(GridRecords(single), GridRecords(restored));
        Assert.Equal(Design(paired), Design(Change(restored, ("SummaryCalculation", "SumAndColumnPercentage"))));
    }

    private static ReportDocument SalesPair(TableColumnType type)
    {
        var other = type == TableColumnType.Number ? TableColumnType.Integer : TableColumnType.Number;
        var blank = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", [
            new("Region", TableColumnType.Text), new("City", TableColumnType.Text), new("Quarter", TableColumnType.Text),
            new("Amount", type), new("Net", type), new("Other", other)]));
        var initial = ReportDocument.Open(blank.InsertCrossTab(new("", Header(blank), "First", 0, 0,
            ["Sales.Region", "Sales.City"], ["Sales.Quarter"], "Sales.Amount")));
        return Change(initial, ("SummaryCalculation", "SumAndColumnPercentage"));
    }

    [Theory]
    [InlineData(TableColumnType.Number)]
    [InlineData(TableColumnType.Integer)]
    public void RebindingACustomizedPairPreservesEveryFormatAndTheOtherGrid(TableColumnType type)
    {
        var pair = SalesPair(type);
        var two = ReportDocument.Open(pair.InsertCrossTab(new("", Header(pair), "Second", 0, 5000,
            ["Sales.Region"], ["Sales.Quarter"], "Sales.Amount")));
        var first = Named(two, "First");
        var grid = first.CrossTab!;
        var total = grid.CellLayouts.Single(c => c.RowLevel == 0 && c.ColumnLevel == 0);
        int index = grid.SummaryCell(total, 1).FormatIndex!.Value;
        var custom = two.SetObjectFormat(new(new("", index) { FormatDialog = true }, [new("DecimalPlaces", "1")]));
        var doc = ReportDocument.Open(custom);
        var target = new FormatTarget("", first.FormatIndex!.Value) { CrossTabExpert = true };
        var properties = doc.InspectFormat(target).Properties;
        Assert.DoesNotContain(properties, p => p.Key == "SummaryCalculation" || p.Key.StartsWith("SummaryOperation", StringComparison.Ordinal));
        var source = Assert.Single(properties, p => p.Key == "SummarizedField");
        Assert.Equal(["Sales.Amount", "Sales.Net"], source.Choices!.Select(c => c.Value));
        Assert.Equal(custom, doc.SetObjectFormat(new(target, [new("SummarizedField", "Sales.Amount")])));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("SummarizedField", "Sales.Other")])));
        var saved = doc.SetObjectFormat(new(target, [new("SummarizedField", "Sales.Net"), new("ShowGrid", "false")]));
        var edited = ReportDocument.Open(saved);
        var rebound = Named(edited, "First").CrossTab!;
        Assert.False(rebound.Options.ShowGrid);
        Assert.Null(rebound.SummaryError);
        Assert.All(rebound.Measures, m => Assert.Equal("Sales.Net", m.Field));
        Assert.Equal(1, rebound.SummaryNumber(rebound.CellLayouts.Single(c => c.RowLevel == 0 && c.ColumnLevel == 0), 1)!.Decimals);
        Assert.Equal("Sales.Amount", Assert.Single(Named(edited, "Second").CrossTab!.Measures).Field);
        // Both summaries refer to Net's database slot. The Sum has a Number result even for an Int32 source.
        var entries = TslvReader.ReadAll(NativeReportFixture.Payload(saved)).Where(r => r.Tag == 127).ToArray();
        var sum = new NativeSummaryDefinition("", 0, 0, new("Sales.Net", 0, 4), new("", 0, ushort.MaxValue));
        Assert.Equal(sum.Encode(new(6, 8, 8)), entries[0].Data[..^4]);
        Assert.Equal((sum with { ColumnPercentage = true }).Encode(new(7, 8, 8)), entries[1].Data[..^4]);
        var back = edited.SetObjectFormat(new(target, [new("SummarizedField", "Sales.Amount"), new("ShowGrid", "true")]));
        Assert.Equal(NativeReportFixture.Payload(custom), NativeReportFixture.Payload(back));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnIntegerPairWithAnUnexpectedResultTypeCannotBeRebound(bool percentage)
    {
        var pair = SalesPair(TableColumnType.Integer);
        var invalid = NativeReportFixture.ReplaceContents(pair.SaveDesign(new()), "", stored =>
        {
            var payload = ContentsCodec.Decode(stored);
            var entry = TslvReader.ReadAll(payload).Where(r => r.Tag == 127).ElementAt(percentage ? 1 : 0);
            Assert.True(NativeDatabaseFields.Nested(entry.Data, 126, out var body));
            var summary = NativeSummaryDefinition.Read(body)!;
            var replacement = summary.Encode(percentage ? new(6, 8, 8) : new(4, 4, 4));
            Assert.Equal(entry.Data.Length - 4, replacement.Length);
            replacement.CopyTo(payload, entry.StreamOffset + 8);
            return ContentsCodec.Encode(payload, stored);
        });
        var doc = ReportDocument.Open(invalid);
        var target = Expert(doc);
        Assert.DoesNotContain(doc.InspectFormat(target).Properties, p => p.Key == "SummarizedField");
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("SummarizedField", "Sales.Net")])));
    }

    // The numeric result and six-byte suffix of a stored column percentage. Keep the original cell formats.
    internal static byte[] ColumnPercentage(byte[] report, int target = 0) => NativeReportFixture.ReplaceContents(report, "", stored =>
    {
        var payload = ContentsCodec.Decode(stored);
        var records = TslvReader.ReadAll(payload).Where(r => r.Tag == 127).ToArray();
        var record = records[target];
        Assert.True(NativeDatabaseFields.Nested(records[0].Data, 126, out var body));
        var summary = NativeSummaryDefinition.Read(body)!;
        Assert.True(NativeDatabaseFields.Nested(summary.Encode(new(7, 8, 8)), 126, out var numeric));
        byte[] percent = NativeControlWriter.Frame(126, [..numeric[..^4], 0, 0, 0, 1, 0, 0]);
        byte[] entry = NativeControlWriter.Frame(127, [..percent, ..record.Data[^4..]]);
        return ContentsCodec.Encode([..payload[..record.StreamOffset], ..entry,
            ..payload[(record.StreamOffset + 8 + record.Data.Length)..]], stored);
    });

    [Fact]
    public async Task ColumnPercentagesUseAllTheRowsOfEachQuarterYearAndReport()
    {
        var doc = ReportDocument.Open(ColumnPercentage(Insert().SaveDesign(new())));
        var saved = doc.SaveDesign(new());
        var reopened = ReportDocument.Open(saved);
        var data = Data(Records);
        string[] expected = [
            ExpectedPreview[0],
            "East / Ashby | 33.33 | 71.43 | 0.00 | 40.00 | 62.50 | 0.00 | 52.63 | 44.25",
            "East / Brook | 0.00 | 28.57 | 0.00 | 5.33 | 0.00 | 0.00 | 0.00 | 3.54",
            "East / Total | 33.33 | 100.00 | 0.00 | 45.33 | 62.50 | 0.00 | 52.63 | 47.79",
            "West / Cliff | 66.67 | 0.00 | 100.00 | 54.67 | 0.00 | 133.33 | 21.05 | 43.36",
            "West / Dale | 0.00 | 0.00 | 0.00 | 0.00 | 37.50 | -33.33 | 26.32 | 8.85",
            "West / Total | 66.67 | 0.00 | 100.00 | 54.67 | 37.50 | 100.00 | 47.37 | 52.21",
            "Total | 100.00 | 100.00 | 100.00 | 100.00 | 100.00 | 100.00 | 100.00 | 100.00"];
        Assert.Equal(expected, Preview(reopened, data));
        Assert.Contains("column total", Grid(reopened).CrossTab!.Description);
        var printed = await PrintedReport.RenderAsync(saved, data);
        Assert.Empty(printed.Warnings);
        Assert.Equal([
            "East Ashby 33.33 71.43 0.00 40.00", "Brook 0.00 28.57 0.00 5.33", "Total 33.33 100.00 0.00 45.33",
            "West Cliff 66.67 0.00 100.00 54.67", "Dale 0.00 0.00 0.00 0.00", "Total 66.67 0.00 100.00 54.67",
            "Total 100.00 100.00 100.00 100.00"], Lines(printed.Pdf, 1)[2..]);
        Assert.Equal([
            "62.50 0.00 52.63 44.25", "0.00 0.00 0.00 3.54", "62.50 0.00 52.63 47.79",
            "0.00 133.33 21.05 43.36", "37.50 -33.33 26.32 8.85", "37.50 100.00 47.37 52.21",
            "100.00 100.00 100.00 100.00"], Lines(printed.Pdf, 2)[2..]);
    }

    [Fact]
    public async Task APercentageTooLargeForThePreviewStopsThePrintToo()
    {
        byte[] report = ColumnPercentage(Insert(["Sales.Region"], ["Sales.Quarter"]).SaveDesign(new()));
        var rows = JsonSerializer.Deserialize<JsonElement>("""
            [{"Region":"A","Quarter":"Q1","Amount":10000000000000000000000000000},
             {"Region":"B","Quarter":"Q1","Amount":-10000000000000000000000000000},
             {"Region":"C","Quarter":"Q1","Amount":1}]
            """);
        var error = Assert.Throws<ArgumentException>(() => Preview(ReportDocument.Open(report), rows));
        Assert.Contains("supported numeric range", error.Message);
        var print = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, rows));
        Assert.Equal(error.Message, print.Message);
    }

    private static byte[] FormatPercentage(byte[] report, int index)
    {
        var custom = ReportDocument.Open(report).SetObjectFormat(new(new("", index) { FormatDialog = true },
            [new("SystemDefaults", "false"), new("DecimalPlaces", "2")]));
        return ConditionalDecimalsTests.WithCurrencyFormulas(custom, index, null, null,
            storedSymbol: "%", symbolType: 2, position: 3);
    }

    [Fact]
    public async Task ACurrencyColumnThatAddsToZeroLeavesAllSharesBlank()
    {
        byte[] saved = Insert(["Sales.Region"], ["Sales.Quarter"]).SaveDesign(new());
        byte[] report = ColumnPercentage(StatisticCurrencyTests.AsCurrency(saved, "Sales", Columns, 4));
        var doc = ReportDocument.Open(report);
        Assert.Equal(2, doc.Layout.Inputs!.Types["Sales.Amount"]);
        var grid = Grid(doc).CrossTab!;
        foreach (var cell in grid.CellLayouts)
            report = FormatPercentage(report, grid.SummaryCell(cell, 0).FormatIndex!.Value);
        doc = ReportDocument.Open(report);
        var rows = JsonSerializer.Deserialize<JsonElement>("""
            [{"Region":"A","Quarter":"Q1","Amount":0.10},{"Region":"B","Quarter":"Q1","Amount":0.20},
             {"Region":"C","Quarter":"Q1","Amount":-0.30},{"Region":"A","Quarter":"Q2","Amount":0.15},
             {"Region":"B","Quarter":"Q2","Amount":0.45}]
            """);
        Assert.Equal(["Sales.Region | Q1 | Q2 | Total", "A |  | 25.00% | 41.67%", "B |  | 75.00% | 108.33%",
            "C |  | 0.00% | -50.00%", "Total |  | 100.00% | 100.00%"], Preview(doc, rows));
        var print = await PrintedReport.RenderAsync(report, rows);
        Assert.Empty(print.Warnings);
        Assert.Equal(["Q1 Q2 Total", "A 25.00% 41.67%", "B 75.00% 108.33%", "C 0.00% -50.00%", "Total 100.00% 100.00%"],
            Lines(print.Pdf, 1));
    }

    [Fact]
    public async Task AHiddenTotalStillDividesTheColumnAndAZeroTotalLeavesItBlank()
    {
        var oneLevel = Insert(["Sales.Region"], ["Sales.Quarter"]);
        var doc = ReportDocument.Open(ColumnPercentage(oneLevel.SaveDesign(new())));
        doc = Change(doc, ("SuppressColumnGrandTotals", "true"), ("SuppressRowGrandTotals", "true"));
        var grid = Grid(doc).CrossTab!;
        var detail = grid.CellLayouts.Single(c => c.RowLevel == 1 && c.ColumnLevel == 1);
        int index = grid.SummaryCell(detail, 0).FormatIndex!.Value;
        byte[] report = FormatPercentage(doc.SaveDesign(new()), index);
        var data = Data([["East", "A", 2025, "Q1", 7], ["West", "B", 2025, "Q1", -7],
            ["East", "A", 2025, "Q2", 12], ["West", "B", 2025, "Q2", 36]]);
        var reopened = ReportDocument.Open(report);
        Assert.Equal(["Sales.Region | Q1 | Q2", "East |  | 25.00%", "West |  | 75.00%"], Preview(reopened, data));
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        Assert.Equal(["Q1 Q2", "East 25.00%", "West 75.00%"], Lines(printed.Pdf, 1));
    }

    // An unrecognized percentage record stops only a print that shows it.
    [Fact]
    public async Task AGridWithoutACalculationStopsOnlyAPrintThatShowsIt()
    {
        byte[] Percentage(byte[] report) => NativeReportFixture.ReplaceContents(report, "", stored =>
        {
            byte[] payload = ContentsCodec.Decode(stored);
            foreach (var summary in TslvReader.ReadAll(payload).Where(r => r.Tag == 127))
                if (NativeDatabaseFields.Nested(summary.Data, 126, out var body)) payload[summary.StreamOffset + 8 + 8 + body.Length - 1] ^= 1;
            return ContentsCodec.Encode(payload, stored);
        });
        var data = JsonSerializer.SerializeToElement(new { rows = Data(Records), subreports = new { Child = Data(Records) } });
        var rows = JsonSerializer.SerializeToElement(new { rows = Data(Records) });
        byte[] shown = Percentage(Insert().SaveDesign(new()));
        Assert.Contains("as a percentage", (await Assert.ThrowsAnyAsync<Exception>(() => PrintedReport.RenderAsync(shown, rows))).Message);

        var doc = Insert();
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Grid(doc).FormatIndex!.Value) { FormatDialog = true }, [new("Suppress", "true")])));
        Assert.NotEmpty((await PrintedReport.RenderAsync(Percentage(doc.SaveDesign(new())), rows)).Pdf);

        doc = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", Columns));
        doc = ReportDocument.Open(doc.InsertControl(new("", Header(doc), "Subreport", "Child", new(0, 0, 9000, 1500)) { Report = shown, ReportName = "Child.rpt" }));
        var placement = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Subreport");
        Assert.NotEmpty((await PrintedReport.RenderAsync(doc.SetObjectFormat(new(new("", placement.FormatIndex!.Value) { FormatDialog = true }, [new("Suppress", "true")])), data)).Pdf);
        byte[] parent = doc.SetObjectFormat(new(new("", placement.FormatIndex!.Value), [new("OnDemand", "true")]));
        var printed = await PrintedReport.RenderAsync(parent, data);
        Assert.Contains("as a percentage", (await Assert.ThrowsAnyAsync<Exception>(() => SubreportPreview.RenderAsync(parent, data, [Assert.Single(printed.Links).Target]))).Message);
    }

    // Crystal's Suppress Subtotal: the Int16 that starts 78 bytes before the end of an outer level's condition.
    private static byte[] SuppressSubtotal(byte[] report, params string[] levels) => NativeReportFixture.ReplaceContents(report, "", envelope =>
    {
        var payload = ContentsCodec.Decode(envelope);
        foreach (string level in levels)
        {
            var record = TslvReader.ReadAll(payload).Single(r => r.Tag == 229 && r.ReadMutf8String(0, out _) == level);
            int at = record.Data.Length - 77;
            Assert.Equal([0xff, 0xff, 0, 0, 0, 0], record.Data[(at - 5)..(at + 1)]);
            payload[record.StreamOffset + 8 + at] ^= 1;
        }
        return ContentsCodec.Encode(payload, envelope);
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ASuppressedSubtotalIsLeftOutAndStaysSuppressed(bool rows, bool columns)
    {
        string[] levels = [..(rows ? new[] { "Sales.Region" } : []), ..(columns ? new[] { "Sales.Year" } : [])];
        byte[] report = SuppressSubtotal(Insert().SaveDesign(new()), levels);
        string[][] full = ExpectedPreview.Select(line => line.Split(" | ")).ToArray();
        int[] kept = Enumerable.Range(0, full[0].Length).Where(i => !columns || !full[0][i].EndsWith("/ Total", StringComparison.Ordinal)).ToArray();
        string[] expected = full.Where(line => !rows || !line[0].EndsWith("/ Total", StringComparison.Ordinal))
            .Select(line => string.Join(" | ", kept.Select(i => line[i]))).ToArray();
        Assert.Equal((rows ? 6 : 8, columns ? 7 : 9), (expected.Length, kept.Length));

        // Another change to the grid keeps the option.
        var doc = ReportDocument.Open(report);
        Assert.Equal(expected, Preview(doc, Data(Records)));
        doc = Change(doc, ("ShowGrid", "false"));
        Assert.Equal(expected, Preview(doc, Data(Records)));
        Assert.Equal(TslvReader.ReadAll(NativeReportFixture.Payload(report)).Where(r => r.Tag == 229).Select(r => Convert.ToHexString(r.Data)),
            TslvReader.ReadAll(Design(doc)).Where(r => r.Tag == 229).Select(r => Convert.ToHexString(r.Data)));

        var printed = await PrintedReport.RenderAsync(report, Data(Records));
        Assert.Empty(printed.Warnings);
        var lines = Enumerable.Range(1, PrintedReport.ReadPage(printed.Pdf, 1).Count).SelectMany(page => Lines(printed.Pdf, page)).ToArray();
        Assert.Equal(PrintedWithout(rows, columns), lines);
    }

    // Worked out from ExpectedPreview. Without the year totals the grid fits on one sheet.
    private static string[] PrintedWithout(bool rows, bool columns)
    {
        string[] lines = columns ? [
            "2,025.00 2,026.00 Total", "Q1 Q2 Q4 Q1 Q2",
            "East Ashby 100.00 50.00 0.00 100.00 0.00 250.00", "Brook 0.00 20.00 0.00 0.00 0.00 20.00",
            "Total 100.00 70.00 0.00 100.00 0.00 270.00",
            "West Cliff 200.00 0.00 5.00 0.00 40.00 245.00", "Dale 0.00 0.00 0.00 60.00 -10.00 50.00",
            "Total 200.00 0.00 5.00 60.00 30.00 295.00", "Total 300.00 70.00 5.00 160.00 30.00 565.00"] : [
            "2,025.00", "Q1 Q2 Q4 Total",
            "East Ashby 100.00 50.00 0.00 150.00", "Brook 0.00 20.00 0.00 20.00",
            "West Cliff 200.00 0.00 5.00 205.00", "Dale 0.00 0.00 0.00 0.00", "Total 300.00 70.00 5.00 375.00",
            "2,026.00 Total", "Q1 Q2 Total",
            "100.00 0.00 100.00 250.00", "0.00 0.00 0.00 20.00",
            "0.00 40.00 40.00 245.00", "60.00 -10.00 50.00 50.00", "160.00 30.00 190.00 565.00"];
        return rows && columns ? [..lines.Where((_, i) => i is not (4 or 7))] : lines;
    }

    private static string[] Lines(byte[] pdf, int page) => PrintedReport.ReadPage(pdf, page).Text
        .Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    // Eight regions of ten cities over two years, with gaps: enough rows for three pages of two sheets.
    private static List<object[]> ManyRecords()
    {
        var records = new List<object[]>();
        for (int r = 1; r <= 8; r++)
        for (int c = 1; c <= 10; c++)
        for (int year = 2025; year <= 2026; year++)
        for (int q = 1; q <= 4; q++)
        {
            if ((r + c + q + year) % 5 == 0) continue;
            string region = "R" + r, city = FormattableString.Invariant($"{region}-C{c:00}"), quarter = "Q" + q;
            records.Add([region, city, year, quarter, (r * 100 + c * 7 + q * 3 + (year - 2025) * 11) % 97 - 20]);
            if ((r * c + q) % 7 == 0) records.Add([region, city, year, quarter, 1]);
        }
        return records;
    }

    // The rows as the printed grid lists them: every city, then its region's total, then the grand total.
    // Each value is summed straight from the records.
    private static List<(string? Region, string? City, decimal[] Values)> Expected(List<object[]> records)
    {
        var columns = new List<(int? Year, string? Quarter)>();
        foreach (int year in records.Select(r => (int)r[2]).Distinct().Order())
        {
            columns.AddRange(records.Where(r => (int)r[2] == year).Select(r => (string)r[3]).Distinct().Order(StringComparer.Ordinal)
                .Select(q => ((int?)year, (string?)q)));
            columns.Add((year, null));
        }
        columns.Add((null, null));
        decimal Sum(string? region, string? city, (int? Year, string? Quarter) column) => records.Where(r =>
            (region == null || (string)r[0] == region) && (city == null || (string)r[1] == city) &&
            (column.Year == null || (int)r[2] == column.Year) && (column.Quarter == null || (string)r[3] == column.Quarter))
            .Sum(r => (decimal)(int)r[4]);
        var rows = new List<(string?, string?, decimal[])>();
        foreach (string region in records.Select(r => (string)r[0]).Distinct().Order(StringComparer.Ordinal))
        {
            foreach (string city in records.Where(r => (string)r[0] == region).Select(r => (string)r[1]).Distinct().Order(StringComparer.Ordinal))
                rows.Add((region, city, columns.Select(c => Sum(region, city, c)).ToArray()));
            rows.Add((region, null, columns.Select(c => Sum(region, null, c)).ToArray()));
        }
        rows.Add((null, null, columns.Select(c => Sum(null, null, c)).ToArray()));
        return rows;
    }

    [Fact]
    public async Task AGridOverSeveralPagesPrintsEveryRowAndColumnOnce()
    {
        var records = ManyRecords();
        var expected = Expected(records);
        Assert.Equal(89, expected.Count);
        var doc = Insert();
        var printed = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data(records));
        int pages = PrintedReport.ReadPage(printed.Pdf, 1).Count;
        Assert.Equal(6, pages);
        var seen = new List<(string[] Captions, decimal[] Values)>();
        for (int page = 1; page <= pages; page += 2)
        {
            // Both sheets of a page repeat their headings: the years and quarters on top.
            var left = Lines(printed.Pdf, page);
            var right = Lines(printed.Pdf, page + 1);
            Assert.Equal(["2,025.00", "Q1 Q2 Q3 Q4 Total"], left[..2]);
            Assert.Equal(["2,026.00 Total", "Q1 Q2 Q3 Q4 Total"], right[..2]);
            Assert.Equal(left.Length, right.Length);
            for (int line = 2; line < left.Length; line++)
            {
                var words = left[line].Split(' ');
                int first = Array.FindIndex(words, w => w[0] is '-' or (>= '0' and <= '9'));
                seen.Add((words[..first], words[first..].Concat(right[line].Split(' ')).Select(Number).ToArray()));
            }
        }
        Assert.Equal(expected.Count, seen.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            var (region, city, values) = expected[i];
            Assert.Equal(values, seen[i].Values);
            if (city == null) Assert.Equal(["Total"], seen[i].Captions);
            else Assert.Contains(seen[i].Captions, (string[][])[[region!, city], [city]]);
        }
        // The design preview has the same 89 rows of numbers.
        var preview = doc.PreviewCrossTab(Grid(doc).Id, Data(records).GetRawText());
        Assert.Equal(expected.Select(e => e.Values), preview.Rows.Select(r => r[1..].Select(Number).ToArray()));
    }

    private static decimal Number(string text) => decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture);

    [Fact]
    public void LevelsCanBeAddedMovedRemovedAndRebound()
    {
        var single = Insert(["Sales.Region"], ["Sales.Year"]);
        var sheet = ReportDocument.Open(single.SaveDesign(new())).InspectFormat(Expert(single)).Properties;
        Assert.Equal(["RowLevel1", "RowLevel2", "ColumnLevel1", "ColumnLevel2"],
            sheet.Where(p => p.Key.Contains("Level", StringComparison.Ordinal)).Select(p => p.Key));
        // Both editors add rank and percentile rows beside a "SummaryOperation{n}" choice.
        Assert.DoesNotContain(sheet, p => p.Key.StartsWith("SummaryOperation", StringComparison.Ordinal));

        // Add the inner level on each axis.
        var both = Change(single, ("RowLevel2", "Sales.City"), ("ColumnLevel2", "Sales.Quarter"));
        Assert.Equal(ExpectedPreview, Preview(both, Data(Records)));
        Assert.Equal(Design(Insert()), Design(both));

        // Swap the row levels, then swap them back: the file returns to the same bytes.
        var moved = Change(both, ("RowLevel1", "Sales.City"), ("RowLevel2", "Sales.Region"));
        Assert.Equal(["Sales.City", "Sales.Region"], Grid(moved).CrossTab!.Rows.Select(a => a.Field));
        var rows = Preview(moved, Data(Records));
        Assert.Equal("Sales.City / Sales.Region | 2025 / Q1 | 2025 / Q2 | 2025 / Q4 | 2025 / Total | 2026 / Q1 | 2026 / Q2 | 2026 / Total | Total", rows[0]);
        Assert.Equal("Ashby / East | 100.00 | 50.00 | 0.00 | 150.00 | 100.00 | 0.00 | 100.00 | 250.00", rows[1]);
        Assert.Equal("Ashby / Total | 100.00 | 50.00 | 0.00 | 150.00 | 100.00 | 0.00 | 100.00 | 250.00", rows[2]);
        Assert.Equal(ExpectedPreview[^1], rows[^1]);
        Assert.Equal(Design(both), Design(Change(moved, ("RowLevel1", "Sales.Region"), ("RowLevel2", "Sales.City"))));

        // Remove the quarter level and rebind the region level to another field after reopening.
        var removed = ReportDocument.Open(Change(both, ("ColumnLevel2", "")).SaveDesign(new()));
        Assert.Equal(["Sales.Year"], Grid(removed).CrossTab!.Columns.Select(a => a.Field));
        // The section keeps its height; the grid itself is the one an insert writes.
        Assert.Equal(Grid(Insert(["Sales.Region", "Sales.City"], ["Sales.Year"])).Bounds, Grid(removed).Bounds);
        var rebound = Change(removed, ("RowLevel1", "Sales.Channel"));
        Assert.Equal(["Sales.Channel", "Sales.City"], Grid(rebound).CrossTab!.Rows.Select(a => a.Field));
        var channel = Preview(rebound, Data(Records));
        // Shop holds the odd amounts (Cliff's 5), Web the even ones.
        Assert.Equal([
            "Sales.Channel / Sales.City | 2025 | 2026 | Total",
            "Shop / Cliff | 5.00 | 0.00 | 5.00", "Shop / Total | 5.00 | 0.00 | 5.00",
            "Web / Ashby | 150.00 | 100.00 | 250.00", "Web / Brook | 20.00 | 0.00 | 20.00", "Web / Cliff | 200.00 | 40.00 | 240.00",
            "Web / Dale | 0.00 | 50.00 | 50.00", "Web / Total | 370.00 | 190.00 | 560.00",
            "Total | 375.00 | 190.00 | 565.00"], channel);
    }

    [Fact]
    public void TheSummaryCanCountInsteadOfAdd()
    {
        var counted = Change(Insert(), ("SummaryCalculation", "Count"));
        Assert.Equal("Count of Sales.Amount", Assert.Single(Grid(counted).CrossTab!.Measures).Label);
        var rows = Preview(counted, Data(Records));
        Assert.Equal("East / Ashby | 1 | 1 | 0 | 2 | 2 | 0 | 2 | 4", rows[1]);
        Assert.Equal("Total | 2 | 2 | 1 | 5 | 3 | 3 | 6 | 11", rows[^1]);
    }

    [Fact]
    public void AnInsertNeedsDistinctSupportedFieldsInAReportBand()
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", Columns));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        NewCrossTab Request(int section, string[] rows, string[] columns, string value = "Sales.Amount") =>
            new("", section, "Grid", 0, 0, rows, columns, value);
        Assert.Throws<ArgumentException>(() => doc.InsertCrossTab(Request(details, ["Sales.Region"], ["Sales.Year"])));
        Assert.Throws<ArgumentException>(() => doc.InsertCrossTab(Request(Header(doc), ["Sales.Region"], ["Sales.Region"])));
        Assert.Throws<ArgumentException>(() => doc.InsertCrossTab(Request(Header(doc), ["Sales.Region"], [])));
        Assert.Throws<ArgumentException>(() => doc.InsertCrossTab(Request(Header(doc), ["Sales.Region"], ["Sales.Nothing"])));
        Assert.Throws<ArgumentException>(() => doc.InsertCrossTab(Request(Header(doc), ["Sales.Region"], ["Sales.Year"], "Sales.City")));
        var counted = doc.InsertCrossTab(Request(Header(doc), ["Sales.Region"], ["Sales.Year"], "Sales.City") with { Function = "Count" });
        Assert.Equal("Count of Sales.City", Grid(ReportDocument.Open(counted)).CrossTab!.Measures[0].Label);
    }

    // Entries that follow the grid's own in the field list: another grid's, a chart's, and a formula that is placed
    // and that another formula reads.
    private static ReportDocument Surround(ReportDocument doc)
    {
        int Section(string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        doc = ReportDocument.Open(doc.InsertCrossTab(new("", Section("Report footer"), "Second", 0, 0, ["Sales.Channel", "Sales.Region"], ["Sales.Year"], "Sales.Amount")));
        doc = ReportDocument.Open(doc.InsertControl(new("", Section("Report footer"), "Chart", "Trend", new(0, 3000, 7000, 4000))
            { Chart = new("Bar", "Sales.Region", [new("Sales.Amount")]) }));
        doc = ReportDocument.Open(doc.SetScript(new("", "Double", "Crystal", "Number", "{Sales.Amount} * 2")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Triple", "Crystal", "Number", "{@Double} + {Sales.Amount}")));
        foreach (string name in new[] { "Double", "Triple" })
            doc = ReportDocument.Open(doc.InsertControl(new("", Section("Details"), "Field", name, new(name == "Double" ? 0 : 1500, 0, 1400, 240))
                { BindingKind = "Formula", Binding = "@" + name }));
        return doc;
    }

    private static LayoutObject Named(ReportDocument doc, string name) => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);

    private static ReportDocument WithoutLevels(ReportDocument doc, params string[] keys) => ReportDocument.Open(doc.SetObjectFormat(new(
        new FormatTarget("", Named(doc, "SalesGrid").FormatIndex!.Value) { CrossTabExpert = true }, keys.Select(k => new PropertyEdit(k, "")).ToArray())));

    [Theory]
    [InlineData("ColumnLevel2")]
    [InlineData("RowLevel2")]
    [InlineData("RowLevel2", "ColumnLevel2")]
    public async Task ALevelIsRemovedAfterOtherFieldsWereAdded(params string[] keys)
    {
        // Removing the level first and then adding the rest gives the same design as the other order.
        var expected = Surround(WithoutLevels(Insert(), keys));
        var actual = WithoutLevels(Surround(Insert()), keys);
        Assert.Equal(Design(expected), Design(actual));

        var printed = await PrintedReport.RenderAsync(actual.SaveDesign(new()), Data(Records));
        Assert.Empty(printed.Warnings);
        // Ashby's first record is 100, so its formulas print 200 and 300.
        Assert.Contains("200.00 300.00", string.Join('\n', Lines(printed.Pdf, 1).Concat(Lines(printed.Pdf, 2))));
    }

    [Fact]
    public void RemovingAGridLevelRenumbersTheFormulaInsideText()
    {
        byte[] WithText(ReportDocument doc)
        {
            doc = ReportDocument.Open(doc.SetScript(new("", "Double", "Crystal", "Number", "{Sales.Amount} * 2")));
            int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            doc = ReportDocument.Open(doc.InsertControl(new("", details, "Text", "Example", new(0, 0, 2500, 250), "Value")));
            var font = TextContentTests.Inspect(doc, "Example").Paragraphs[0].Runs[0].Font;
            return TextContentTests.Set(doc, "Example", new TextContentParagraph([
                new("Value ", font), new("", font) { FieldKind = "Formula", Field = "@Double" }]));
        }

        // Removing the level first and then adding the text gives the same field slots as the other order.
        var expected = WithText(WithoutLevels(Insert(), "ColumnLevel2"));
        var actual = WithoutLevels(ReportDocument.Open(WithText(Insert())), "ColumnLevel2");
        Assert.Equal(NativeReportFixture.Payload(expected), Design(actual));
    }

    [Fact]
    public void RemovingAPercentageRenumbersALaterGridsSummary()
    {
        var pair = Change(Insert(), ("SummaryCalculation", "SumAndColumnPercentage"));
        var before = Surround(pair);
        var target = new FormatTarget("", Named(before, "SalesGrid").FormatIndex!.Value) { CrossTabExpert = true };
        var single = ReportDocument.Open(before.SetObjectFormat(new(target, [new("SummaryCalculation", "Sum")])));
        Assert.Equal(Design(Surround(Change(pair, ("SummaryCalculation", "Sum")))), Design(single));
        var restored = ReportDocument.Open(single.SetObjectFormat(new(target, [new("SummaryCalculation", "SumAndColumnPercentage")])));
        Assert.Equal(Named(before, "Second").CrossTab!.Description, Named(restored, "Second").CrossTab!.Description);
        Assert.True(Named(restored, "SalesGrid").CrossTab!.Measures[1].ColumnPercentage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletedGridTakesItsFieldEntriesWithIt(bool pair)
    {
        var blank = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", Columns));
        var before = Surround(pair ? Change(Insert(), ("SummaryCalculation", "SumAndColumnPercentage")) : Insert());
        Assert.Contains("Row #257 Order", Formulas(before));
        Assert.DoesNotContain(before.Layout.ReportFields, f => f.Source.EndsWith(" Order", StringComparison.Ordinal));
        var after = ReportDocument.Open(before.DeleteControl(Named(before, "SalesGrid").Id));

        // Only the first grid's four order formulas, four group names and summaries are gone.
        static int[] Census(ReportDocument doc)
        {
            var payload = Design(doc);
            var pool = NativeFieldPool.Locate(payload, Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(payload))!;
            return new[] { NativeFieldPool.Database, NativeFieldPool.Formula, NativeFieldPool.GroupName, NativeFieldPool.Summary }.Select(pool.Count).ToArray();
        }
        Assert.Equal(Census(before).Zip([0, 4, 4, pair ? 2 : 1], (n, own) => n - own), Census(after));
        Assert.DoesNotContain(Formulas(after), f => f.EndsWith("#257 Order", StringComparison.Ordinal) || f.EndsWith("#258 Order", StringComparison.Ordinal));

        // The other objects keep their fields and their numbers.
        Assert.Equal(Named(before, "Second").CrossTab!.Description, Named(after, "Second").CrossTab!.Description);
        Assert.Equal(before.PreviewCrossTab(Named(before, "Second").Id, Data(Records).GetRawText()).Rows,
            after.PreviewCrossTab(Named(after, "Second").Id, Data(Records).GetRawText()).Rows);
        Assert.Equal(Named(before, "Trend").Detail, Named(after, "Trend").Detail);
        var printed = await PrintedReport.RenderAsync(after.SaveDesign(new()), Data(Records));
        Assert.Empty(printed.Warnings);
        Assert.Contains("200.00 300.00", string.Join('\n', Lines(printed.Pdf, 1)));

        // The number is free again, and a new grid is written as in a report that never had one.
        var alone = Insert();
        var empty = ReportDocument.Open(alone.DeleteControl(Grid(alone).Id));
        Assert.Equal(Census(blank), Census(empty));
        Assert.Contains("Row #257 Order", Formulas(ReportDocument.Open(empty.InsertCrossTab(new("", Header(empty), "Again", 0, 0, ["Sales.Region"], ["Sales.Year"], "Sales.Amount")))));
    }

    // The names of all stored formulas, with those that a grid sorts by.
    private static string[] Formulas(ReportDocument doc)
    {
        var payload = Design(doc);
        return [.. NativeFormula.Read(payload, Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(payload)).OfType<NativeFormula>().Select(f => f.Name)];
    }

    // A field in the report footer that shows the order formula of the grid's first row level. An earlier version offered it as a field.
    private static ReportDocument ShowOrder(ReportDocument doc)
    {
        const string own = "Row #999 Order", order = "Row #257 Order";
        doc = ReportDocument.Open(doc.SetScript(new("", own, "Crystal", "String", "\"x\"")));
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        byte[] placed = doc.InsertControl(new("", footer, "Field", "RegionOrder", new(0, 0, 1600, 240)) { BindingKind = "Formula", Binding = "@" + own });
        return ReportDocument.Open(NativeReportFixture.ReplaceContents(placed, "", encoded =>
        {
            byte[] payload = ContentsCodec.Decode(encoded);
            var names = NativeFormula.Read(payload, Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(payload)).Select(f => f?.Name).ToList();
            var references = NativeFieldPool.FindReferences(payload, "@" + own, NativeFieldPool.Formula.Pool, names.IndexOf(own));
            if (references.Count == 0) references = NativeFieldPool.FindReferences(payload, own, NativeFieldPool.Formula.Pool, names.IndexOf(own));
            Assert.NotEmpty(references);
            foreach (var reference in references)
                for (int i = 0; i < order.Length; i++) payload[reference.SlotAt - 2 - order.Length + i] = (byte)(order[i] ^ reference.Mask);
            NativeFieldPool.Renumber(payload, references, names.IndexOf(order));
            return ContentsCodec.Encode(payload, encoded);
        }));
    }

    // A field placed elsewhere still shows the order formula, so a deleted grid leaves its entries.
    [Fact]
    public void ADeletedGridLeavesTheEntriesThatAnotherObjectUses()
    {
        var doc = ShowOrder(Insert());
        var deleted = ReportDocument.Open(doc.DeleteControl(Grid(doc).Id));
        Assert.Contains("Row #257 Order", Formulas(deleted));
        Assert.Equal("@Row #257 Order", Named(deleted, "RegionOrder").Binding);
    }

    [Fact]
    public void AGridFromCrystalKeepsItsOneLevelEditors()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt")));
        var grid = Grid(doc);
        var sheet = doc.InspectFormat(new FormatTarget("", grid.FormatIndex!.Value) { CrossTabExpert = true });
        Assert.DoesNotContain(sheet.Properties, p => p.Key.Contains("Level", StringComparison.Ordinal) || p.Key == "SummarizedField");
        Assert.Contains(sheet.Properties, p => p.Key == "RowFields");
        // A second grid would switch off this grid's row and column editors: they need it to be the only one.
        Assert.Null(doc.Layout.CrossTabFields);
        var error = Assert.Throws<ArgumentException>(() => doc.InsertCrossTab(new("", Header(doc), "", 0, 0, ["x"], ["y"], "z")));
        Assert.Contains("from Crystal Reports", error.Message, StringComparison.Ordinal);
    }

    // Print names a field by its column, with other characters than letters, digits and "_" made "_".
    // "Area ID" and "Area_ID" would print as one field, so neither can be a level or the summary.
    [Fact]
    public void FieldsThatShareAPrintNameAreNotOffered()
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", [..Columns,
            new("Area ID", TableColumnType.Text), new("Area_ID", TableColumnType.Text),
            new("Net-Amount", TableColumnType.Number), new("Net_Amount", TableColumnType.Number), new("#Code", TableColumnType.Text)]));
        var fields = doc.Layout.CrossTabFields!;
        Assert.DoesNotContain(fields.Levels, f => f.StartsWith("Sales.Area", StringComparison.Ordinal));
        // Print reads a name with a field prefix as a running total, formula or parameter.
        Assert.DoesNotContain("Sales.#Code", fields.Levels);
        Assert.Contains("Sales.Region", fields.Levels);
        Assert.DoesNotContain(fields.Counted, f => f.StartsWith("Sales.Area", StringComparison.Ordinal) || f.StartsWith("Sales.Net", StringComparison.Ordinal));
        Assert.Contains("Sales.Amount", fields.Numbers);
        Assert.DoesNotContain(fields.Numbers, f => f.StartsWith("Sales.Net", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => doc.InsertCrossTab(new("", Header(doc), "", 0, 0, ["Sales.Area ID"], ["Sales.Year"], "Sales.Amount")));
        Assert.Throws<ArgumentException>(() => doc.InsertCrossTab(new("", Header(doc), "", 0, 0, ["Sales.Region"], ["Sales.Year"], "Sales.Net-Amount")));
    }

    // A level change rewrites the grid's order formulas and group names. A field placed elsewhere on one of
    // them would then show another level, or a removed one, so the change is refused.
    [Fact]
    public void LevelsStayWhileAnotherObjectUsesTheGridsFields()
    {
        var doc = Insert();
        var shared = ShowOrder(doc);
        var error = Assert.Throws<ArgumentException>(() => Change(shared, ("RowLevel1", "Sales.Channel")));
        Assert.Contains("Another object uses", error.Message, StringComparison.Ordinal);
        Assert.Equal(["Sales.Channel", "Sales.City"], Grid(Change(doc, ("RowLevel1", "Sales.Channel"))).CrossTab!.Rows.Select(a => a.Field));
    }

    // Under the mask of another record, the text "0002V0102" reads as a reference to the formula F in slot 2, the
    // first after a one-level grid's own. It must stay as it is, so the grid leaves its entries.
    [Fact]
    public void ATextThatLooksLikeAReferenceIsNotChanged()
    {
        var doc = Insert(["Sales.Region"], ["Sales.Year"]);
        doc = ReportDocument.Open(doc.SetScript(new("", "F", "Crystal", "Number", "1")));
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        doc = ReportDocument.Open(doc.InsertControl(new("", footer, "Text", "Code", new(0, 0, 2000, 240)) { Text = "0002V0102" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", footer, "Field", "Value", new(0, 300, 2000, 240)) { BindingKind = "Formula", Binding = "@F" }));
        var deleted = ReportDocument.Open(doc.DeleteControl(Grid(doc).Id));
        Assert.Equal("0002V0102", Named(deleted, "Code").Text);
        Assert.Equal("@F", Named(deleted, "Value").Binding);
        Assert.DoesNotContain(deleted.Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null);
    }

    // A formula's text is followed by its purpose, which for a group selection is the number of the summary pool.
    [Theory]
    [InlineData("Sum({Sales.Amount}) > 0")]
    [InlineData("Sum({Sales.Amount}) > 0 // Sales.Amount")]
    public void AGroupSelectionDoesNotKeepADeletedGridsEntries(string text)
    {
        var doc = Insert(["Sales.Region"], ["Sales.Year"]);
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Group selection");
        doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean", text) { Ordinal = selection.Ordinal, Kind = selection.Kind }));
        var deleted = ReportDocument.Open(doc.DeleteControl(Grid(doc).Id));
        Assert.DoesNotContain("Row #257 Order", Formulas(deleted));
        Assert.Equal(text, deleted.Layout.Scripts.Single(s => s.Kind == "Group selection").Text);
    }

    // Crystal's Cross-Tab Expert has these calculations. No stored example or print shows enough to add one.
    [Theory]
    [InlineData("Percentage", "a percentage")]
    [InlineData("WeightedAverage", "a weighted average")]
    [InlineData("Correlation", "a correlation")]
    [InlineData("Covariance", "a covariance")]
    public void ACalculationWithoutAStoredExampleIsRefusedByName(string function, string name)
    {
        var doc = Insert();
        var error = Assert.Throws<ArgumentException>(() => Change(doc, ("SummaryCalculation", function)));
        Assert.Contains($"cannot show {name} in a cross-tab", error.Message, StringComparison.Ordinal);
        error = Assert.Throws<ArgumentException>(() => doc.InsertCrossTab(new("", Header(doc), "", 0, 0, ["Sales.Region"], ["Sales.Year"], "Sales.Amount") { Function = function }));
        Assert.Contains($"cannot show {name} in a cross-tab", error.Message, StringComparison.Ordinal);
    }

    // The order formulas take their names from the grid number. A formula of the same name stays the only one.
    [Fact]
    public void AGridNumberDoesNotReuseAFormulaName()
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", Columns));
        doc = ReportDocument.Open(doc.SetScript(new("", "Row #257 Order", "Crystal", "String", "\"mine\"")));
        var inserted = ReportDocument.Open(doc.InsertCrossTab(new("", Header(doc), "", 0, 0, ["Sales.Region"], ["Sales.Year"], "Sales.Amount")));
        Assert.Single(Formulas(inserted), "Row #257 Order");
        Assert.Contains("Row #513 Order", Formulas(inserted));
    }

    // A formula made after the insert can take the name of a later level's order formula. Adding that
    // level would then list two formulas of one name, so it is refused.
    [Fact]
    public void ALevelDoesNotTakeAnotherFormulasName()
    {
        var doc = Insert(["Sales.Region"], ["Sales.Year"]);
        doc = ReportDocument.Open(doc.SetScript(new("", "Row #258 Order", "Crystal", "String", "\"mine\"")));
        var error = Assert.Throws<ArgumentException>(() => Change(doc, ("RowLevel2", "Sales.City")));
        Assert.Contains("Row #258 Order", error.Message, StringComparison.Ordinal);
        Assert.Equal(["Sales.Year", "Sales.Quarter"], Grid(Change(doc, ("ColumnLevel2", "Sales.Quarter"))).CrossTab!.Columns.Select(a => a.Field));
    }

    // A grid that prints its grand totals first ("Before") prints its subtotals first too.
    [Fact]
    public void ASubtotalTakesTheGrandTotalsPosition()
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";
        XElement Box(string name, string value) => new(ns + "Textbox", new XAttribute("Name", name), new XElement(ns + "Value", value));
        XElement Level(string field, XElement? subtotal) => new(ns + "RowGrouping", new XElement(ns + "DynamicRows",
            new XElement(ns + "Grouping", new XAttribute("Name", field + "Group")),
            subtotal, new XElement(ns + "ReportItems", Box(field + "Box", "=Fields!" + field + ".Value"))));
        var matrix = new XElement(ns + "Matrix", new XElement(ns + "RowGroupings",
            Level("Region", new XElement(ns + "Subtotal", new XElement(ns + "ReportItems", Box("GrandTotal", "Total")),
                new XElement(ns + "Position", "Before"))),
            Level("City", null)));
        _ = new XDocument(new XElement(ns + "Report", matrix));
        var grid = new CrossTabDefinition([new("Sales.Region", null), new("Sales.City", null)], [new("Sales.Year", null)],
            [new("Sales.Amount", "Sum")], new(true, true, true));
        Assert.True(PrintCrossTabSubtotals.Apply(matrix, grid, null));
        var subtotal = matrix.Descendants(ns + "DynamicRows").Last().Element(ns + "Subtotal")!;
        Assert.Equal("Before", (string?)subtotal.Element(ns + "Position"));
        Assert.Equal("Total", (string?)subtotal.Descendants(ns + "Value").Single());

        // With the grand total suppressed there is no position to copy. The stored total cell above the
        // data cell says totals first, as the converter reads it for the grand total.
        var bare = new XElement(ns + "Matrix", new XElement(ns + "RowGroupings", Level("Region", null), Level("City", null)));
        _ = new XDocument(new XElement(ns + "Report", bare));
        static Majorsilence.Crystal.Model.Objects.CrossTabCellLayout Cell(int row, int top) =>
            new() { RowLevel = row, ColumnLevel = 1, Box = new Majorsilence.Crystal.Model.ObjectBounds(3000, top, 1400, 440) };
        var first = grid with { Options = new(true, false, true), CellLayouts = [Cell(0, 440), Cell(1, 880), Cell(2, 1320)] };
        Assert.True(PrintCrossTabSubtotals.Apply(bare, first, null));
        Assert.Equal("Before", (string?)bare.Descendants(ns + "DynamicRows").Last().Element(ns + "Subtotal")!.Element(ns + "Position"));
        var after = new XElement(ns + "Matrix", new XElement(ns + "RowGroupings", Level("Region", null), Level("City", null)));
        _ = new XDocument(new XElement(ns + "Report", after));
        Assert.True(PrintCrossTabSubtotals.Apply(after, grid with { CellLayouts = [Cell(2, 440), Cell(0, 1320)] }, null));
        Assert.Null(after.Descendants(ns + "DynamicRows").Last().Element(ns + "Subtotal")!.Element(ns + "Position"));
    }
}
