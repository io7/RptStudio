using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Graphics.Colors;
using Xunit;

namespace RptStudio.Tests;

// One invented report with a cross-tab in its header, a chart in its footer and a running total of
// a formula in Details. A cross-tab and a chart both add order formulas and group names to the field
// list, so each is inserted before and after the other.
//          Q1          Q2     Total
// East     100 + 30    50     180
// West     200         40     240
// Total    330         90     420
public sealed class ChartBesideCrossTabTests
{
    private const string BarColour = "#3A6598";

    private static readonly (string Region, string City, string Quarter, int Amount)[] Records =
        [("East", "Ashby", "Q1", 100), ("East", "Brook", "Q2", 50), ("West", "Cliff", "Q1", 200), ("West", "Dale", "Q2", 40), ("East", "Brook", "Q1", 30)];

    // Twice the amount, added up record by record.
    private static readonly string[] RunningTotals = ["200.00", "300.00", "700.00", "780.00", "840.00"];

    private static JsonElement Rows() => JsonSerializer.SerializeToElement(Records.Select(r =>
        new Dictionary<string, object> { ["Region"] = r.Region, ["City"] = r.City, ["Quarter"] = r.Quarter, ["Amount"] = r.Amount }));

    private static int Section(ReportDocument doc, string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);

    private static ReportDocument WithCrossTab(ReportDocument doc) => ReportDocument.Open(doc.InsertCrossTab(
        new("", Section(doc, "Report header"), "SalesGrid", 0, 0, ["Sales.Region"], ["Sales.Quarter"], "Sales.Amount")));

    private static ReportDocument WithChart(ReportDocument doc) => ReportDocument.Open(doc.InsertControl(
        new("", Section(doc, "Report footer"), "Chart", "SalesChart", new(0, 0, 7200, 4320))
        { Chart = new("Bar", "Sales.Quarter", [new NewChartValue("Sales.Amount")]) }));

    private static ReportDocument WithRunningTotal(ReportDocument doc)
    {
        doc = ReportDocument.Open(doc.SetScript(new("", "Twice", "Crystal", "Number", "{Sales.Amount} * 2")));
        // The picker lists the user's formula, not the order formulas that a cross-tab and a chart store.
        Assert.Equal(["@Twice"], doc.Layout.RunningTotalOptions!.Sources.Select(s => s.Source).Where(s => s.StartsWith('@')));
        doc = ReportDocument.Open(doc.InsertRunningTotal(new("", "Doubled", "@Twice", "Sum")));
        return ReportDocument.Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "DoubledSoFar", new(0, 0, 1800, 240))
            { Binding = "#Doubled", BindingKind = "Running total" }));
    }

    private static ReportDocument Build(bool crossTabFirst)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Sales",
            [new("Region", TableColumnType.Text), new("City", TableColumnType.Text), new("Quarter", TableColumnType.Text), new("Amount", TableColumnType.Number)]));
        doc = crossTabFirst ? WithChart(WithCrossTab(doc)) : WithCrossTab(WithChart(doc));
        return WithRunningTotal(doc);
    }

    private static LayoutObject Grid(ReportDocument doc) => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);

    private static LayoutObject Chart(ReportDocument doc) => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Chart");

    private static string[] Preview(ReportDocument doc) => doc.PreviewCrossTab(Grid(doc).Id, Rows().GetRawText()).Rows.Select(r => string.Join(" ", r)).ToArray();

    private static async Task AssertPrint(ReportDocument doc, string[] grid, bool chart)
    {
        var printed = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Rows());
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var pages = pdf.GetPages().ToArray();
        var lines = pages.SelectMany(p => p.GetWords().GroupBy(w => Math.Round(w.BoundingBox.Bottom)).OrderByDescending(g => g.Key)
            .Select(g => string.Join(" ", g.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text)))).ToArray();
        Assert.All(grid, line => Assert.Contains(line, lines));
        Assert.Equal(RunningTotals, lines.Where(l => RunningTotals.Contains(l)));
        var bars = pages.SelectMany(p => p.Paths).Where(p => p.IsFilled && Hex(p.FillColor) == BarColour)
            .Select(p => p.GetBoundingRectangle()!.Value).OrderBy(r => r.Left).ToArray();
        if (!chart)
        {
            Assert.Empty(bars);
            return;
        }
        Assert.Equal(2, bars.Length);
        Assert.Equal(330d / 90, bars[0].Height / bars[1].Height, 2);
    }

    private static string Hex(IColor? color)
    {
        if (color == null) return "";
        var (r, g, b) = color.ToRGBValues();
        return $"#{(int)Math.Round(r * 255):X2}{(int)Math.Round(g * 255):X2}{(int)Math.Round(b * 255):X2}";
    }

    private static readonly string[] OneLevel = ["East 130.00 50.00 180.00", "West 200.00 40.00 240.00", "Total 330.00 90.00 420.00"];

    [Theory, InvariantCulture]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EachPrintsItsOwnValuesInEitherOrder(bool crossTabFirst)
    {
        var doc = Build(crossTabFirst);
        Assert.Equal(OneLevel, Preview(doc));
        Assert.Equal("Bar", Chart(doc).Chart!.Type!.Name);
        Assert.True(Chart(doc).Chart!.Data!.Editable);
        await AssertPrint(doc, OneLevel, chart: true);
    }

    [Theory, InvariantCulture]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EachKeepsItsFieldsWhenTheOtherChanges(bool crossTabFirst)
    {
        var doc = Build(crossTabFirst);
        var expert = new FormatTarget("", Grid(doc).FormatIndex!.Value) { CrossTabExpert = true };
        doc = ReportDocument.Open(doc.SetObjectFormat(new(expert, [new("RowLevel2", "Sales.City")])));
        Assert.Equal(["Sales.Region", "Sales.City"], Grid(doc).CrossTab!.Rows.Select(a => a.Field));
        Assert.Equal(["Sales.Quarter"], Chart(doc).Chart!.Data!.Categories.Select(c => c.Name));
        string[] twoLevels = ["East Ashby 100.00 0.00 100.00", "Brook 30.00 50.00 80.00", "Total 130.00 50.00 180.00",
            "West Cliff 200.00 0.00 200.00", "Dale 0.00 40.00 40.00", "Total 200.00 40.00 240.00", "Total 330.00 90.00 420.00"];
        await AssertPrint(doc, twoLevels, chart: true);

        var chartExpert = new FormatTarget("", Chart(doc).FormatIndex!.Value) { ChartExpert = true };
        doc = ReportDocument.Open(doc.SetObjectFormat(new(chartExpert, [new("ChartCategory", "Sales.Region")])));
        Assert.Equal(["Sales.Region"], Chart(doc).Chart!.Data!.Categories.Select(c => c.Name));
        Assert.Equal(["Sales.Region", "Sales.City"], Grid(doc).CrossTab!.Rows.Select(a => a.Field));

        doc = ReportDocument.Open(doc.DeleteControl(Chart(doc).Id));
        await AssertPrint(doc, twoLevels, chart: false);
    }
}
