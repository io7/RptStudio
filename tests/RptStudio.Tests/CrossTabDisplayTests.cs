using RptStudio.Core;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser.Chunks;
using Xunit;

namespace RptStudio.Tests;

public sealed class CrossTabDisplayTests
{
    [Fact]
    public void InvoiceAgingShowsTwoDecimalsAndZeroAtAnEmptyIntersection()
    {
        var report = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt")));
        var grid = Assert.Single(report.Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null);
        string data = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AgingPreview.json"));
        var preview = report.PreviewCrossTab(grid.Id, data);
        Assert.Equal(new[] { "@AgingBucket", "East", "West", "Total" }, preview.Headers);
        Assert.Equal(new[] { "Current", "-2.25", "0.00", "-2.25" }, preview.Rows[0]);
        Assert.Equal(new[] { "Late", "0.00", "1,234.50", "1,234.50" }, preview.Rows[1]);
        Assert.Equal(new[] { "Total", "-2.25", "1,234.50", "1,232.25" }, preview.Rows[2]);
        Assert.Equal(new[] { "Total", "" }, Assert.Single(report.PreviewCrossTab(grid.Id, "[]").Rows));
    }

    [Fact]
    public void DuplicateSummaryDisplaySlotsDoNotShiftTheFormatOfAFollowingCount()
    {
        var tags = new[] { 185, 215, 161, 161, 161, 216, 186 };
        var records = tags.Select(tag => new TslvRecord { Tag = tag }).ToList();
        var cells = new[] { Control(2, 2, "Sum of Work.Amount"), Control(3, 3, "Sum of Work.Amount"), Control(4, 4, "Count of Work.Amount") };
        var native = new CrossTabObject
        {
            Cells = [new("Amount", AggregateFunction.Sum), new("Amount", AggregateFunction.Count)],
            CellLayouts = [new() { SummaryFormats = [
                new() { FormatString = "#,##0.00" }, new() { FormatString = "0%" }, new() { FormatString = "0' items'" }] }]
        };

        var grid = CrossTabDefinition.Read(records, Control(0, 6, null), native, cells, "en-US");
        var preview = CrossTabPreview.Build(grid, """[{"Work.Amount":10},{"Work.Amount":20}]""", 1);
        Assert.Equal("2 items", preview.Rows[^1][^1]);

        static ControlRecord Control(int start, int end, string? reference) => new()
        {
            Start = start, End = end, Reference = reference, Name = "", Id = start.ToString(),
            Section = 0, Kind = reference == null ? "Cross-tab" : "Field", Bounds = new(0, 0, 0, 0)
        };
    }

    [Fact]
    public void AllNullSumsAndTheirTotalsUseTheStoredZeroFormat()
    {
        var stored = new ObjectFormat { FormatString = "0.00" };
        var grid = new CrossTabDefinition([new("Team", null)], [], [new("Amount", "Sum")], new(true, true, true))
        {
            CellLayouts = [new() { RowLevel = 1, SummaryFormats = [stored] }, new() { SummaryFormats = [stored] }]
        };
        var preview = CrossTabPreview.Build(grid, """[{"Team":"A","Amount":null}]""");
        Assert.Equal(new[] { "A", "0.00", "0.00" }, preview.Rows[0]);
        Assert.Equal(new[] { "Total", "0.00", "0.00" }, preview.Rows[1]);
        Assert.Equal("", CrossTabPreview.Build(grid, "[]").Rows[^1][^1]);
    }

    [Fact]
    public void UnresolvedCurrencySymbolUsesTheReportsDecimalSeparator()
    {
        var grid = new CrossTabDefinition([], [], [new("Amount", "Sum")], new(true, true, true))
        {
            NumberLanguage = "de-DE", CellLayouts = [new() { SummaryFormats = [
                new() { FormatString = ObjectFormat.CurrencySymbolStandIn + "#,##0.00" }] }]
        };
        Assert.Equal("1234,5", CrossTabPreview.Build(grid, """[{"Amount":1234.5}]""").Rows[^1][^1]);
    }

    [Theory]
    [InlineData("Sum", "0,00 kr")]
    [InlineData("Count", "0,00 kr")]
    [InlineData("Average", "")]
    [InlineData("Minimum", "")]
    [InlineData("Maximum", "")]
    public void EmptyCellUsesTheSelectedMeasureAndTheReportsSeparators(string function, string empty)
    {
        const string format = "#,##0.00' kr';(#,##0.00' kr')";
        var grid = new CrossTabDefinition([new("Team", null)], [new("Month", null)],
            [new("Amount", "Sum"), new("Amount", function)], new(true, true, true))
        {
            NumberLanguage = "de-DE",
            CellLayouts = [
                Cell(1, 1, format), Cell(1, 0, "0.0' row'"),
                Cell(0, 1, "0.0' column'"), Cell(0, 0, "0.00' grand'")]
        };
        const string rows = """[{"Team":"A","Month":"Jan","Amount":-1234.5},{"Team":"B","Month":"Feb","Amount":2}]""";
        var preview = CrossTabPreview.Build(grid, rows, measureIndex: 1);
        Assert.Equal(empty, preview.Rows[0][1]);
        if (function == "Count") Assert.Equal("1,00 kr", preview.Rows[0][2]);
        else Assert.Equal("(1.234,50 kr)", preview.Rows[0][2]);
        Assert.EndsWith(" row", preview.Rows[0][3]);
        Assert.EndsWith(" column", preview.Rows[2][2]);
        Assert.EndsWith(" grand", preview.Rows[2][3]);

        static CrossTabCellLayout Cell(int row, int column, string format) => new()
        {
            RowLevel = row, ColumnLevel = column,
            SummaryFormats = [new ObjectFormat { FormatString = "0" }, new ObjectFormat { FormatString = format }]
        };
    }
}
