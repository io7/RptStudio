using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class CrossTabMeasureTests
{
    private const string Sum = "Sum of invoice.amount_gross", Count = "Distinct count of invoice.invoice_id";
    private static readonly byte[] Invoice = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
    private static readonly string Invoices = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AgingInvoices.json"));

    [Fact]
    public async Task StackedInvoiceMeasuresMatchEveryPrintedRow()
    {
        var report = ReportDocument.Open(Invoice);
        var id = GridId(report);
        var table = report.PreviewCrossTab(id, Invoices, null);
        Assert.Equal(new[] { "@AgingBucket", "Summary", "East", "West", "Total" }, table.Headers);
        string[][] expected = [
            ["31-60", Sum, "0.00", "1,234.50", "1,234.50"], ["31-60", Count, "0", "1", "1"],
            ["Current", Sum, "-2.25", "0.00", "-2.25"], ["Current", Count, "1", "0", "1"],
            ["Total", Sum, "-2.25", "1,234.50", "1,232.25"], ["Total", Count, "1", "1", "2"]];
        Assert.Equal(expected, table.Rows.ToArray());
        var countOnly = report.PreviewCrossTab(id, Invoices, 1);
        Assert.Equal(new[] { "Total", "1", "1", "2" }, countOnly.Rows[^1]);
        string printed = await Page(Invoice, Invoices);
        for (int i = 0; i < expected.Length; i += 2)
            Assert.Contains(expected[i][0] + " " + string.Join(" ", expected[i][2..]) + "\n" + string.Join(" ", expected[i + 1][2..]), printed);
        Assert.Equal(Invoice, report.SaveDesign(new()));
    }

    [Theory]
    [InlineData("8", null, 7.15)]
    [InlineData("12", null, 10.75)]
    [InlineData("8", "If CurrentFieldValue > 200 Then 18 Else 6", 16.10)]
    [InlineData("8", "If CurrentFieldValue < 200 Then 18 Else 6", 5.40)]
    public async Task SummaryFontUsesItsOwnStoredCellAndAggregatedValue(string fixedSize, string? rule, double selected)
    {
        var target = new FormatTarget("", 10) { FormatDialog = true };
        var formatted = ReportDocument.Open(Invoice).SetObjectFormat(new(target, [new("FontSize", fixedSize, rule)]));
        using var data = JsonDocument.Parse("""
            [{"@AgingBucket":"Current","name":"East","amount_gross":125.03,"invoice_id":1},
             {"@AgingBucket":"Current","name":"East","amount_gross":150.09,"invoice_id":2}]
            """);
        var result = await PrintedReport.RenderAsync(formatted, data.RootElement);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var amounts = pdf.GetPage(1).GetWords().Where(w => w.Text == "275.12").ToArray();
        Assert.Equal(4, amounts.Length);
        var upperRight = amounts.OrderByDescending(w => w.BoundingBox.Bottom).Take(2).MaxBy(w => w.BoundingBox.Left)!;
        Assert.Equal(selected, upperRight.Letters[0].PointSize, 2);
        Assert.All(amounts.Except([upperRight]), w => Assert.Equal(8.95, w.Letters[0].PointSize, 2));
    }

    [Theory]
    [InlineData("246.8537", "246.8500", "246.85")]
    [InlineData("1.225", "1.2300", "1.23")]
    [InlineData("-1.225", "-1.2300", "-1.23")]
    public async Task DecimalPlacesAndRoundingApplyOnlyToTheSelectedSubtotal(string amount, string expected, string unchanged)
    {
        var target = new FormatTarget("", 10) { FormatDialog = true };
        var formatted = ReportDocument.Open(Invoice).SetObjectFormat(new(target, [new("SystemDefaults", "false"), new("DecimalPlaces", "4")]));
        using var data = JsonDocument.Parse($$"""[{"@AgingBucket":"Current","name":"East","amount_gross":{{amount}},"invoice_id":1}]""");
        var reopened = ReportDocument.Open(formatted);
        var preview = reopened.PreviewCrossTab(GridId(reopened), data.RootElement.GetRawText(), 0);
        Assert.Equal(expected, preview.Rows[0][^1]);
        var result = await PrintedReport.RenderAsync(formatted, data.RootElement);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        var selected = Assert.Single(words, w => w.Text == expected);
        var adjacent = words.Where(w => w.Text == unchanged).ToArray();
        Assert.Equal(3, adjacent.Length);
        Assert.True(selected.BoundingBox.Left > adjacent.OrderByDescending(w => w.BoundingBox.Bottom).First().BoundingBox.Left);
    }

    [Fact]
    public async Task SystemFormattedSummaryIgnoresADormantCustomDecimalSetting()
    {
        var report = ReportDocument.Open(Invoice);
        // Explicitly preserve the machine setting as some historical files do.
        foreach (int index in new[] { 8, 10, 12, 14 })
            report = ReportDocument.Open(report.SetObjectFormat(new(new("", index),
                [new("SystemDefaults", "true"), new("DecimalPlaces", "4")])));
        using var data = JsonDocument.Parse("""[{"@AgingBucket":"Current","name":"East","amount_gross":246.8537,"invoice_id":1}]""");
        var result = await PrintedReport.RenderAsync(report.SaveDesign(new()), data.RootElement);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(4, pdf.GetPage(1).GetWords().Count(w => w.Text == "246.85"));
    }

    [Fact]
    public async Task TotalsRecountInvoiceIdsSharedByRowsAndColumns()
    {
        const string data = """
            [{"@AgingBucket":"Current","name":"East","amount_gross":2,"invoice_id":10},
             {"@AgingBucket":"Current","name":"West","amount_gross":3,"invoice_id":10},
             {"@AgingBucket":"Late","name":"East","amount_gross":4,"invoice_id":10},
             {"@AgingBucket":"Late","name":"West","amount_gross":5,"invoice_id":11}]
            """;
        var report = ReportDocument.Open(Invoice);
        var table = report.PreviewCrossTab(GridId(report), data, null);
        Assert.Equal(new[] { "Current", Count, "1", "1", "1" }, table.Rows[1]);
        Assert.Equal(new[] { "Late", Count, "1", "1", "2" }, table.Rows[3]);
        Assert.Equal(new[] { "Total", Count, "1", "2", "2" }, table.Rows[^1]);
        Assert.Contains("Total 6.00 8.00 14.00\n1 2 2", await Page(Invoice, data));
    }

    [Fact]
    public async Task ShortWideNativeCellsPutEachColumnsMeasuresSideBySide()
    {
        // Change the four grid cell boxes in a fictional copy to the proportions of SAP's horizontal CrossTab.
        byte[] horizontal = NativeReportFixture.ReplaceContents(Invoice, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var cells = TslvReader.ReadAll(payload).Where(r => r.Tag == 215).ToArray();
            Assert.Equal(4, cells.Length);
            foreach (var cell in cells)
            {
                var box = cell.ParseChildren().Single(b => b.Tag == 214);
                int start = cell.StreamOffset + 8 + box.StreamOffset + 8;
                Write(12, 2200);
                Write(14, 250);
                void Write(int offset, int value)
                {
                    payload[start + offset] = (byte)((value >> 8) ^ 215 ^ 214);
                    payload[start + offset + 1] = (byte)(value ^ 215 ^ 214);
                }
            }
            return ContentsCodec.Encode(payload, envelope);
        });
        var report = ReportDocument.Open(horizontal);
        var table = report.PreviewCrossTab(GridId(report), Invoices, null);
        Assert.Equal(new[] { "@AgingBucket", "East · " + Sum, "East · " + Count, "West · " + Sum, "West · " + Count,
            "Total · " + Sum, "Total · " + Count }, table.Headers);
        Assert.Equal(new[] { "Total", "-2.25", "1", "1,234.50", "1", "1,232.25", "2" }, table.Rows[^1]);
        Assert.Contains(string.Join(" ", table.Rows[^1]), await Page(horizontal, Invoices));
    }

    [Fact]
    public void DistinctCountPreservesJsonScalarTypesAndIgnoresNulls()
    {
        var grid = new CrossTabDefinition([], [], [new("Id", "DistinctCount")], new(true,true,true));
        const string data = """[{"Id":1},{"Id":1.00},{"Id":"1"},{"Id":true},{"Id":"true"},{"Id":false},{"Id":null}]""";
        Assert.Equal("5", CrossTabPreview.Build(grid, data).Rows[^1][^1]);
        Assert.Equal("0", CrossTabPreview.Build(grid, """[{"Id":null}]""").Rows[^1][^1]);
        Assert.Contains("Distinct count", Assert.Throws<ArgumentException>(() => CrossTabPreview.Build(grid, """[{"Id":[]}]""")).Message);
    }

    [Fact]
    public void ChoosingOneMeasureRequiresOnlyItsInputAndNamesAnUnsupportedSummary()
    {
        var grid = new CrossTabDefinition([], [], [new("Amount", "Sum"), new("Other", "Percentage")], new(true,true,true));
        Assert.Equal("7", CrossTabPreview.Build(grid, """[{"Amount":7}]""").Rows[^1][^1]);
        Assert.Contains("Percentage of Other", Assert.Throws<ArgumentException>(() => CrossTabPreview.BuildAll(grid, "[]")).Message);
        var report = ReportDocument.Open(Invoice);
        string firstOnly = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AgingPreview.json"));
        Assert.Contains("invoice.invoice_id", Assert.Throws<ArgumentException>(() => report.PreviewCrossTab(GridId(report), firstOnly, null)).Message);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void MultipleMeasuresRespectBothStoredGrandTotalSwitches(bool rowTotals, bool columnTotals)
    {
        var before = ReportDocument.Open(Invoice);
        string id = GridId(before);
        var saved = before.SaveDesign(new() { Grids = { [id] = new(true, rowTotals, columnTotals) } });
        var table = ReportDocument.Open(saved).PreviewCrossTab(id, Invoices, null);
        Assert.Equal(rowTotals, table.Headers.Contains("Total"));
        Assert.Equal(columnTotals ? 6 : 4, table.Rows.Count);
        Assert.Equal(columnTotals, table.Rows[^1][0] == "Total");
        Assert.All(table.Rows, row => Assert.Equal(table.Headers.Count, row.Length));
    }

    [Fact]
    public void PreviewBudgetCountsEveryMeasure()
    {
        var grid = new CrossTabDefinition([new("r",null)], [new("c",null)], [new("v","Sum"),new("v","Count")], new(true,true,true));
        string data = JsonSerializer.Serialize(Enumerable.Range(0, 46).Select(i => new { r=i, c=i, v=i }));
        Assert.Equal(47, CrossTabPreview.Build(grid, data).Rows.Count);
        Assert.Contains("4,096", Assert.Throws<ArgumentException>(() => CrossTabPreview.BuildAll(grid, data)).Message);
    }

    [Fact]
    public void StackedMeasuresHonorATotalAboveAndToTheLeftOfTheDataCell()
    {
        var grid = new CrossTabDefinition([new("r", null)], [new("c", null)],
            [new("v", "Sum"), new("v", "Average")], new(true,true,true))
        {
            CellLayouts = [
                new() { RowLevel = 1, ColumnLevel = 1, Box = new(480, 480, 1000, 440) },
                new() { RowLevel = 0, ColumnLevel = 1, Box = new(480, 0, 1000, 440) },
                new() { RowLevel = 1, ColumnLevel = 0, Box = new(0, 480, 1000, 440) }]
        };
        var preview = CrossTabPreview.BuildAll(grid, """[{"r":"A","c":"East","v":4},{"r":"B","c":"East","v":6}]""");
        Assert.Equal(new[] { "r", "Summary", "Total", "East" }, preview.Headers);
        Assert.Equal(new[] { "Total", "Sum of v", "10", "10" }, preview.Rows[0]);
        Assert.Equal(new[] { "Total", "Average of v", "5", "5" }, preview.Rows[1]);
    }

    [Fact]
    public void ColumnOnlyGridHasOneLabeledRowPerStackedSummary()
    {
        var grid = new CrossTabDefinition([], [new("c", null)], [new("v", "Sum"), new("v", "Count")], new(true,true,true))
        {
            CellLayouts = [new() { ColumnLevel = 1, Box = new(0, 0, 1200, 600) }]
        };
        var preview = CrossTabPreview.BuildAll(grid, """[{"c":"East","v":4},{"c":"West","v":6}]""");
        Assert.Equal(new[] { "Summary", "East", "West", "Total" }, preview.Headers);
        Assert.Equal(new[] { "Sum of v", "4", "6", "10" }, preview.Rows[0]);
        Assert.Equal(new[] { "Count of v", "1", "1", "2" }, preview.Rows[1]);
        Assert.Equal(2, preview.Rows.Count);
    }

    private static string GridId(ReportDocument report) =>
        Assert.Single(report.Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null).Id;

    private static async Task<string> Page(byte[] report, string rows)
    {
        using var input = JsonDocument.Parse(rows);
        var print = await PrintedReport.RenderAsync(report, input.RootElement);
        return PrintedReport.ReadPage(print.Pdf, 1).Text.ReplaceLineEndings("\n");
    }
}
