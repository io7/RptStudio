using RptStudio.Core;
using Majorsilence.Crystal.Model.Objects;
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
