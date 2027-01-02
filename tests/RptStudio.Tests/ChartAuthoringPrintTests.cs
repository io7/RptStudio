using System.Xml.Linq;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Colors;
using Xunit;
using static RptStudio.Tests.ChartAuthoringTests;

namespace RptStudio.Tests;

// The shared chart data: two series that differ, a value no record has (Actual for Q4),
// a negative sum (Actual for Q2) and a zero (Planned for Q3).
//            Q1          Q2        Q3       Q4
// Planned    120 + 40    80        0        150
// Actual     95 + 30     -30       60       (none)
// Each test compares the drawn shapes with these sums, worked out by hand.
public sealed class ChartAuthoringPrintTests
{
    private const string Planned = "#3A6598", Actual = "#EFA252", Grid = "#C8C8C8";

    internal static JsonElement Rows(bool empty = false) => JsonSerializer.SerializeToElement(new
    {
        rows = (empty ? [] : new object?[][]
        {
            ["North", "Q1", 120m, 95m, 100m], ["South", "Q1", 40m, 30m, null], ["North", "Q2", 80m, -30m, 50m],
            ["North", "Q3", 0m, 60m, 0m], ["North", "Q4", 150m, null, 140m]
        }).Select(r => new Dictionary<string, object?>
        {
            ["Sales.Region"] = r[0], ["Sales.Quarter"] = r[1], ["Sales.Planned"] = r[2], ["Sales.Actual"] = r[3], ["Sales.Forecast"] = r[4]
        })
    });

    internal static async Task<byte[]> Pdf(ReportDocument doc, JsonElement rows)
    {
        var result = await PrintedReport.RenderAsync(doc.SaveDesign(new()), rows);
        Assert.Empty(result.Warnings);
        return result.Pdf;
    }

    internal static async Task<Page> Print(string type, bool empty = false)
    {
        var doc = Sales();
        doc = ReportDocument.Open(doc.InsertControl(Chart(doc, type, "Sales.Planned", "Sales.Actual")));
        var page = PdfDocument.Open(await Pdf(doc, Rows(empty))).GetPage(1);
        // Every chart is drawn as shapes and text, never as a picture.
        Assert.Empty(page.GetImages());
        return page;
    }

    private static string Hex(IColor? color)
    {
        if (color == null) return "";
        var (r, g, b) = color.ToRGBValues();
        return $"#{(int)Math.Round(r * 255):X2}{(int)Math.Round(g * 255):X2}{(int)Math.Round(b * 255):X2}";
    }

    private static string Text(Page page) => string.Join("\n", page.GetWords().GroupBy(w => Math.Round(w.BoundingBox.Bottom))
        .OrderByDescending(g => g.Key).Select(g => string.Join(" ", g.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text))));

    // The value axis, read from its gridlines: the lowest is low, the highest high.
    private sealed record Axis(double Zero, double Unit, double Left, double Right)
    {
        internal double Value(double y) => (y - Zero) / Unit;
    }

    private static Axis Read(Page page, decimal low, decimal high, int ticks)
    {
        var lines = page.Paths.Where(p => p.IsStroked && Hex(p.StrokeColor) == Grid).Select(p => p.GetBoundingRectangle()!.Value).ToArray();
        Assert.Equal(ticks, lines.Length);
        var ys = lines.Select(r => r.Bottom).Order().ToArray();
        double unit = (ys[^1] - ys[0]) / (double)(high - low);
        return new(ys[0] - (double)low * unit, unit, lines[0].Left, lines[0].Right);
    }

    // The bars of one colour inside the plot, left to right, as (from, to) in values.
    private static (double From, double To)[] Bars(Page page, Axis axis, string color) =>
        page.Paths.Where(p => p.IsFilled && Hex(p.FillColor) == color).Select(p => p.GetBoundingRectangle()!.Value)
            .Where(r => r.Right <= axis.Right + 0.1).OrderBy(r => r.Left)
            .Select(r => (Math.Round(axis.Value(r.Bottom), 2), Math.Round(axis.Value(r.Top), 2))).ToArray();

    internal static void AssertPositiveBars(Page page, int high, int ticks, params int[] values)
    {
        AssertTicks(page, "0", high.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(values.Select(value => (0d, (double)value)), Bars(page, Read(page, 0, high, ticks), Planned));
    }

    // Rules of one colour drawn for a zero.
    private static double[] Rules(Page page, Axis axis, string color) =>
        page.Paths.Where(p => p.IsStroked && Hex(p.StrokeColor) == color && p.GetBoundingRectangle() is { Height: < 0.01 })
            .Select(p => Math.Round(axis.Value(p.GetBoundingRectangle()!.Value.Bottom), 2)).ToArray();

    private static void AssertTicks(Page page, params string[] ticks)
    {
        var words = page.GetWords().Select(w => w.Text).ToHashSet();
        Assert.All(ticks, t => Assert.Contains(t, words));
    }

    private static JsonElement Table(params (string Quarter, decimal? Planned, decimal? Actual)[] rows) => JsonSerializer.SerializeToElement(new
    {
        rows = rows.Select(r => new Dictionary<string, object?>
        {
            ["Sales.Region"] = "North", ["Sales.Quarter"] = r.Quarter, ["Sales.Planned"] = r.Planned, ["Sales.Actual"] = r.Actual, ["Sales.Forecast"] = 1m
        })
    });

    private static async Task<Page> Print(ReportDocument doc, JsonElement rows) => PdfDocument.Open(await Pdf(doc, rows)).GetPage(1);

    private static ReportDocument Placed(string type, params string[] values)
    {
        var doc = Sales();
        return ReportDocument.Open(doc.InsertControl(Chart(doc, type, values)));
    }

    [Fact]
    public async Task ASectionBackgroundKeepsTheAxisOnTheEndsOfTheGridLines()
    {
        var doc = Placed("Bar", "Sales.Planned", "Sales.Actual");
        byte[] shaded = doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionBackColor", "#E0E0E0")]));
        foreach (var report in new[] { doc, ReportDocument.Open(shaded) })
        {
            var page = await Print(report, Rows());
            var grid = page.Paths.First(p => p.IsStroked && Hex(p.StrokeColor) == Grid).GetBoundingRectangle()!.Value;
            var axis = Assert.Single(page.Paths.Where(p => p.IsStroked && Hex(p.StrokeColor) == "#000000")
                .Select(p => p.GetBoundingRectangle()!.Value), r => r.Width < 0.01 && r.Height > 20);
            Assert.Equal(grid.Left, axis.Left, 2);
        }
    }

    // Two tables have an Amount column. The report's dataset names the first table's; a chart of the
    // second table's Amount reads that table's column, or none, never the first table's.
    [Fact]
    public void AChartReadsItsOwnTablesColumn()
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/reporting/2016/01/reportdefinition";
        var set = new XElement(ns + "DataSet", new XElement(ns + "Fields",
            new XElement(ns + "Field", new XAttribute("Name", "Amount"), new XElement(ns + "DataField", "Orders.Amount"))));
        var rows = new System.Data.DataTable();
        rows.Columns.Add("Orders.Amount", typeof(decimal));
        var report = new Majorsilence.Crystal.Model.ReportDefinition();
        Assert.Null(PrintAuthoredChart.FieldColumn(report, set, rows, "Payments.Amount"));
        Assert.Equal("Orders.Amount", PrintAuthoredChart.FieldColumn(report, set, rows, "Orders.Amount")?.ColumnName);
        rows.Columns.Add("Payments.Amount", typeof(decimal));
        Assert.Equal("Payments.Amount", PrintAuthoredChart.FieldColumn(report, set, rows, "Payments.Amount")?.ColumnName);
    }

    // The record selection keeps North's rows: Q1 sums to 120, not 160.
    [Fact, InvariantCulture]
    public async Task ARecordSelectionChartsOnlyTheSelectedRecords()
    {
        var doc = Placed("Bar", "Sales.Planned", "Sales.Actual");
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "{Sales.Region} = \"North\"")
            { Kind = selection.Kind, Ordinal = selection.Ordinal }));
        var page = await Print(doc, Rows());
        var axis = Read(page, -40, 160, 6);
        Assert.Equal([(0, 120), (0, 80), (0, 150)], Bars(page, axis, Planned));
        Assert.DoesNotContain("Not printed", Text(page));
    }

    private static byte[] GroupedChart(string section, bool twoValues, string order = "Ascending")
    {
        var doc = ReportDocument.Open(Sales().InsertGroup(new("", "Sales.Quarter", order, "Sales.Planned")));
        string[] values = twoValues ? ["Sales.Planned", "Sales.Actual"] : ["Sales.Planned"];
        return doc.InsertControl(Chart(doc, "Bar", values) with { Section = Section(doc, section) });
    }

    [Fact, InvariantCulture]
    public async Task DailyCategoriesFollowTheMonthThenTheDayWithinIt()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalStamps.rpt")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.since_date", "Descending") { Interval = "Monthly" }));
        var report = doc.InsertControl(Chart(doc, "Bar", "customer.customer_id") with
            { Chart = new("Bar", "customer.since_date", [new("customer.customer_id")]) });
        var rows = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { ("2026-01-20", 10), ("2026-01-05", 20), ("2026-02-03", 50) }
                .Select(r => new Dictionary<string, object>
                { ["customer.customer_id"] = r.Item2, ["customer.since_date"] = r.Item1 + "T00:00:00" })
        });
        var page = await Print(ReportDocument.Open(report), rows);
        Assert.Equal([(0, 50), (0, 20), (0, 10)], Bars(page, Read(page, 0, 50, 6), Planned));
    }

    [Fact, InvariantCulture]
    public async Task NamedCategoriesFollowTheGroupThenTheValueWithinIt()
    {
        var order = GroupOrderPrintTests.Named("Separate", GroupOrderPrintTests.Group("Later", "OneOf", "Q3; Q4"));
        var report = GroupOrderPrintTests.SetOrder(GroupedChart("Report header", false), "Specified", order);
        var page = await Print(ReportDocument.Open(report), Table(("Q1", 50, 1), ("Q4", 40, 2), ("Q3", 30, 3)));
        Assert.Equal([(0, 30), (0, 40), (0, 50)], Bars(page, Read(page, 0, 50, 6), Planned));
        Assert.Contains("Q3 Q4 Q1", Text(page));
    }

    [Fact, InvariantCulture]
    public async Task GatheredCategoriesIncludeHiddenInnerRecordsInTheOuterSubtotal()
    {
        var doc = ReportDocument.Open(Sales().InsertGroup(new("", "Sales.Quarter", "Ascending", "Sales.Planned")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "Sales.Region", "Ascending", "Sales.Planned")));
        var report = doc.InsertControl(Chart(doc, "Bar", "Sales.Planned"));
        report = TopNPrintTests.Select(report, "Record selection", "{Sales.Planned} < 150");
        report = TopNPrintTests.Select(report, "Group selection", "Sum({Sales.Planned}, {Sales.Region}) > 50");
        report = TopNPrintTests.Rank(report, 1, others: "Rest", field: "Sales.Planned");
        var page = await Print(ReportDocument.Open(report), Rows());
        Assert.Equal([(0, 160), (0, 80)], Bars(page, Read(page, 0, 160, 9), Planned));
        Assert.Contains("Q1 Rest", Text(page));
    }

    [Theory, InvariantCulture]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InnermostBarsIncludeTheFilteredShareOfAGroupInsideOthers(bool twoValues)
    {
        var doc = ReportDocument.Open(Sales().InsertGroup(new("", "Sales.Region", "Ascending", "Sales.Planned")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "Sales.Quarter", "Ascending", "Sales.Planned")));
        string[] values = twoValues ? ["Sales.Planned", "Sales.Actual"] : ["Sales.Planned"];
        var report = doc.InsertControl(Chart(doc, "Bar", values) with { Section = Section(doc, "Report footer") });
        report = TopNPrintTests.Select(report, "Group selection", "Sum({Sales.Planned}, {Sales.Quarter}) <> 9");
        report = TopNPrintTests.Rank(report, 1, others: "Rest", field: "Sales.Planned");
        // B's Q2 is filtered out, but together B and C have one visible Q2 with a subtotal of 15.
        var rows = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { ("A", "Q1", 100), ("B", "Q2", 9), ("B", "Q3", 5), ("C", "Q2", 6), ("C", "Q4", 12) }
                .Select(r => new Dictionary<string, object>
                {
                    ["Sales.Region"] = r.Item1, ["Sales.Quarter"] = r.Item2,
                    ["Sales.Planned"] = r.Item3, ["Sales.Actual"] = r.Item3 / 10m
                })
        });
        var page = await Print(ReportDocument.Open(report), rows);
        var axis = Read(page, 0, 100, 6);
        Assert.Equal([(0, 100), (0, 15), (0, 5), (0, 12)], Bars(page, axis, Planned));
        if (twoValues) Assert.Equal([(0, 10), (0, 1.5), (0, 0.5), (0, 1.2)], Bars(page, axis, Actual));
    }

    private static JsonElement Quarters() => Table(("Q2", 40, 12), ("Q1", 200, null), ("Q3", 80, 15),
        ("Q4", 60, 25), ("Q4", 40, 5), ("Q3", 400, null));

    // The record filter removes the extra 400, the group filter removes Q1 and Top N drops Q2.
    // Q4 occurs twice and ranks ahead of Q3. Neither input nor alphabetical order gives these bars.
    [Theory, InvariantCulture]
    [InlineData("Report header")]
    [InlineData("Report footer")]
    public async Task TheChartFollowsTheGroupsLeftAfterBothSelectionsAndRanking(string section)
    {
        var report = TopNPrintTests.Select(GroupedChart(section, true), "Record selection", "{Sales.Planned} < 300");
        report = TopNPrintTests.Select(report, "Group selection", "Sum({Sales.Planned}, {Sales.Quarter}) <= 100");
        var doc = ReportDocument.Open(TopNPrintTests.Rank(report, 2, field: "Sales.Planned"));
        Assert.Equal("Printed by RptStudio", doc.InspectFormat(Expert(doc)).Properties.Single(p => p.Key == "ChartPrinting").Value);
        var page = await Print(doc, Quarters());
        var axis = Read(page, 0, 100, 6);
        Assert.Equal([(0, 100), (0, 80)], Bars(page, axis, Planned));
        Assert.Equal([(0, 30), (0, 15)], Bars(page, axis, Actual));
        string text = Text(page);
        Assert.Contains("Q4 Q3", text);
        Assert.DoesNotContain("Q1", text);
        Assert.DoesNotContain("Q2", text);
        Assert.DoesNotContain("without a value", text);
    }

    [Theory, InvariantCulture]
    [InlineData("Report header", false)]
    [InlineData("Report footer", false)]
    [InlineData("Report header", true)]
    [InlineData("Report footer", true)]
    public async Task ARecordCategoryIncludesRejectedGroupsButExcludesRejectedRecords(string section, bool rank)
    {
        var doc = ReportDocument.Open(Sales().InsertGroup(new("", "Sales.Region", "Ascending", "Sales.Planned")));
        var report = doc.InsertControl(Chart(doc, "Bar", "Sales.Planned", "Sales.Actual") with { Section = Section(doc, section) });
        report = TopNPrintTests.Select(report, "Record selection", "{Sales.Planned} < 150");
        report = rank ? TopNPrintTests.Rank(report, 1, field: "Sales.Planned")
            : TopNPrintTests.Select(report, "Group selection", "Sum({Sales.Planned}, {Sales.Region}) > 50");
        var page = await Print(ReportDocument.Open(report), Rows());
        // Only North prints. South still adds 40 and 30 to Q1. The record filter removes Q4.
        var axis = Read(page, -40, 160, 6);
        Assert.Equal([(0, 160), (0, 80)], Bars(page, axis, Planned));
        Assert.Equal([0], Rules(page, axis, Planned));
        Assert.Equal([(0, 125), (-30, 0), (0, 60)], Bars(page, axis, Actual));
        Assert.Contains("Q1 Q2 Q3", Text(page));
        Assert.DoesNotContain("Q4", Text(page));
        Assert.DoesNotContain("South", Text(page));
    }

    [Fact, InvariantCulture]
    public async Task ARecordCategoryKeepsItsOwnOrderThroughBothSelectionsAndRanking()
    {
        var doc = ReportDocument.Open(Sales().InsertGroup(new("", "Sales.Planned", "Descending", "Sales.Planned")));
        var report = TopNPrintTests.Select(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned")), "Record selection", "{Sales.Planned} < 300");
        report = TopNPrintTests.Select(report, "Group selection", "Sum({Sales.Planned}, {Sales.Planned}) <= 100");
        report = TopNPrintTests.Rank(report, 2, field: "Sales.Planned");
        var page = await Print(ReportDocument.Open(report), Quarters());
        // Q1's 200 fails group selection, Q4's 60 misses Top N. Only Q3's 400 fails record selection.
        AssertPositiveBars(page, 200, 6, 200, 40, 80, 100);
        Assert.Contains("Q1 Q2 Q3 Q4", Text(page));
    }

    [Fact, InvariantCulture]
    public async Task AnEmptyGroupSelectionKeepsRecordCategoriesUntilTheRecordSelectionIsEmpty()
    {
        var doc = ReportDocument.Open(Sales().InsertGroup(new("", "Sales.Region", "Ascending", "Sales.Planned")));
        var report = TopNPrintTests.Select(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned")), "Group selection", "False");
        var page = await Print(ReportDocument.Open(report), Rows());
        Assert.Equal([(0, 160), (0, 80), (0, 150)], Bars(page, Read(page, 0, 160, 9), Planned));
        report = TopNPrintTests.Select(report, "Record selection", "False");
        Assert.Contains("No data to chart.", Text(await Print(ReportDocument.Open(report), Rows())));
    }

    [Theory, InvariantCulture]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOuterGroupChartsItsFullSubtotalInVisibleOrder(bool rank)
    {
        var doc = ReportDocument.Open(Sales().InsertGroup(new("", "Sales.Quarter", "Descending", "Sales.Planned")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "Sales.Region", "Ascending", "Sales.Planned")));
        var report = doc.InsertControl(Chart(doc, "Bar", "Sales.Planned"));
        report = TopNPrintTests.Select(report, "Record selection", "{Sales.Planned} < 150");
        report = rank ? TopNPrintTests.Rank(report, 1, level: 1, field: "Sales.Planned")
            : TopNPrintTests.Select(report, "Group selection", "Sum({Sales.Planned}, {Sales.Region}) > 50");
        var page = await Print(ReportDocument.Open(report), Rows());
        // Q1's subtotal includes South even though only its North group prints.
        var axis = Read(page, 0, 160, 9);
        Assert.Equal([(0, 80), (0, 160)], Bars(page, axis, Planned));
        Assert.Contains("160.00", Text(page));
        Assert.DoesNotContain("South", Text(page));
        Assert.Equal(rank ? new double[] { 0 } : [], Rules(page, axis, Planned));
    }

    [Fact, InvariantCulture]
    public async Task OneSeriesFollowsDescendingSelectedGroupsAndReportsAnEmptySelection()
    {
        var report = GroupedChart("Report header", false, "Descending");
        var selected = TopNPrintTests.Select(report, "Group selection", "Sum({Sales.Planned}, {Sales.Quarter}) <= 100");
        var page = await Print(ReportDocument.Open(selected), Quarters());
        Assert.Equal([(0, 100), (0, 40)], Bars(page, Read(page, 0, 100, 6), Planned));
        Assert.Contains("Q4 Q2", Text(page));
        var none = TopNPrintTests.Select(report, "Group selection", "False");
        Assert.Contains("No data to chart.", Text(await Print(ReportDocument.Open(none), Quarters())));
    }

    [Theory, InvariantCulture]
    [InlineData(false, false, "Rest")]
    [InlineData(true, false, "Q1")]
    [InlineData(false, true, "Q4")]
    [InlineData(true, true, "Rest")]
    public async Task TheOtherGroupsHaveOneBarEvenWhenTheirNameMatchesASelectedGroup(bool twoValues, bool bottom, string others)
    {
        var rows = Table(("Q1", 50, 5), ("Q2", 40, 4), ("Q3", 30, 3), ("Q4", 10, 1));
        var bytes = TopNPrintTests.Rank(GroupedChart("Report header", twoValues), 2,
            bottom: bottom, others: others, field: "Sales.Planned");
        var page = await Print(ReportDocument.Open(bytes), rows);
        var axis = Read(page, 0, bottom ? 100 : 50, 6);
        double[] sums = bottom ? [10, 30, 90] : [50, 40, 40];
        Assert.Equal(sums.Select(v => (0d, v)), Bars(page, axis, Planned));
        if (twoValues) Assert.Equal(sums.Select(v => (0d, v / 10)), Bars(page, axis, Actual));
        Assert.Contains((bottom ? "Q4 Q3 " : "Q1 Q2 ") + others, Text(page));
    }

    [Fact, InvariantCulture]
    public async Task TheChartUsesRankOrderWhileAnOrdinaryChartKeepsCategoryOrder()
    {
        var rows = Table(("Q2", 80, 0), ("Q4", 20, 0), ("Q1", 100, 0));
        var report = TopNPrintTests.Rank(GroupedChart("Report header", false), 2, bottom: true, field: "Sales.Planned");
        var page = await Print(ReportDocument.Open(report), rows);
        Assert.Equal([(0, 20), (0, 80)], Bars(page, Read(page, 0, 80, 9), Planned));
        Assert.Contains("Q4 Q2", Text(page));
        Assert.DoesNotContain("Q1", Text(page));
        page = await Print(Placed("Bar", "Sales.Planned"), rows);
        Assert.Equal([(0, 100), (0, 80), (0, 20)], Bars(page, Read(page, 0, 100, 6), Planned));
        Assert.Contains("Q1 Q2 Q4", Text(page));
    }

    [Fact, InvariantCulture]
    public async Task AnUnresolvedRankingDoesNotChartAllTheGroups()
    {
        var report = TopNPrintTests.Rank(GroupedChart("Report header", false), 2, field: "Sales.Planned", caption: "Sum of Sales.Actual");
        var result = await PrintedReport.RenderAsync(report, Quarters());
        Assert.Contains(result.Warnings, warning => warning.Contains("cannot calculate the summary that ranks them"));
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Contains("RptStudio cannot determine which groups print", Text(pdf.GetPage(1)));
    }

    // With a subtitle, the title prints above the chart, once.
    [Fact, InvariantCulture]
    public async Task ASubtitlePrintsTheTitleOnce()
    {
        var doc = Edit(Placed("Bar", "Sales.Planned", "Sales.Actual"), ("Caption", "Plan"), ("Subtitle", "Second"));
        var words = (await Print(doc, Rows())).GetWords().ToArray();
        var title = Assert.Single(words, w => w.Text == "Plan");
        var subtitle = Assert.Single(words, w => w.Text == "Second");
        Assert.True(title.BoundingBox.Bottom > subtitle.BoundingBox.Top);
    }

    // A value without a neighbour has no area to fill: it gets a marker.
    [Fact, InvariantCulture]
    public async Task AnAreaValueWithoutNeighboursIsMarked()
    {
        var page = await Print(Placed("Area", "Sales.Planned"), Table(("Q1", 125, 1)));
        var axis = Read(page, 0, 140, 8);
        var marker = Assert.Single(page.Paths.Where(p => p.IsFilled && Hex(p.FillColor) == Planned)
            .Select(p => p.GetBoundingRectangle()!.Value), r => r.Right <= axis.Right);
        Assert.Equal(125, axis.Value((marker.Top + marker.Bottom) / 2), 0.5);
    }

    // A value column with no value in any record is read as text: it is missing everywhere.
    [Fact, InvariantCulture]
    public async Task AColumnWithoutValuesIsMissingEverywhere()
    {
        var page = await Print(Placed("Bar", "Sales.Planned", "Sales.Actual"), Table(("Q1", 40, null), ("Q2", 80, null)));
        var axis = Read(page, 0, 80, 9);
        Assert.Equal([(0, 40), (0, 80)], Bars(page, axis, Planned));
        Assert.Contains("No value: Sum of Actual for Q1; Sum of Actual for Q2", Text(page));
    }

    // Zeros give no share and no slice; the chart says so instead of leaving a gap.
    [Theory, InvariantCulture]
    [InlineData("Percent bar", "Not drawn as shares: Q2 (the values add up to zero)")]
    [InlineData("Pie", "Not drawn, no value above zero: Sum of Actual")]
    public async Task ZerosThatCannotBeDrawnAreNamed(string type, string note)
    {
        var page = await Print(Placed(type, "Sales.Planned", "Sales.Actual"), Table(("Q1", 10, 0), ("Q2", 0, 0)));
        Assert.Contains(note, Text(page));
    }

    // The axis of a very small value still has a step above zero, and a value that a decimal cannot
    // add up or leave room above is named.
    [Theory, InvariantCulture]
    [InlineData("0.0000000000000000000000000001", "Q1", "0", "1E-26")]
    [InlineData("0.00000000000000000000001", "Q1", "0", "2E-24")]
    [InlineData("0.000000000004", "Q1", "0", "4E-12")]
    [InlineData("0.00000000004", "Q1", "0", "0.00000000004")]
    [InlineData("900000000000000000000000000", "Q2", "-900000000000000000000000000", "-1200000000000000000000000000")]
    [InlineData("900000000000000000000000000", "Q2", "900000000000000000000000000", "1000000000000000000000000000")]
    [InlineData("60000000000000000000000000000", "Q1", "60000000000000000000000000000", null)]
    [InlineData("9000000000000000000000000000", "Q1", "0", null)]
    public async Task AVerySmallOrLargeValueDoesNotStopThePrint(string first, string quarter, string second, string? tick)
    {
        var doc = Placed("Bar", "Sales.Planned");
        var data = JsonDocument.Parse($$"""{"rows":[{"Sales.Quarter":"Q1","Sales.Planned":{{first}}},{"Sales.Quarter":"{{quarter}}","Sales.Planned":{{second}}}]}""").RootElement;
        var page = await Print(doc, data);
        if (tick == null)
        {
            Assert.Contains("Not printed: A value is too large for RptStudio to chart.", Text(page));
            return;
        }
        Assert.DoesNotContain("Not printed", Text(page));
        Assert.Contains(page.GetWords(), w => w.Text == tick);
        Assert.Contains(page.Paths, p => p.IsFilled && Hex(p.FillColor) == Planned);
    }

    // Bars that stand side by side do not add up, so both can be large.
    [Theory, InvariantCulture]
    [InlineData(1, 0, 7)]
    [InlineData(-1, -600000000000000000000000000d, 7)]
    public async Task TwoLargeValuesInACategoryPrint(int sign, double low, int ticks)
    {
        const decimal large = 600000000000000000000000000m;
        var data = JsonDocument.Parse($$"""{"rows":[{"Sales.Quarter":"Q1","Sales.Planned":{{large}},"Sales.Actual":{{sign * large}}}]}""").RootElement;
        var page = await Print(Placed("Bar", "Sales.Planned", "Sales.Actual"), data);
        Assert.DoesNotContain("Not printed", Text(page));
        var axis = Read(page, (decimal)low, large, ticks);
        Assert.InRange(Assert.Single(Bars(page, axis, Planned)).To / (double)large, 0.99, 1.01);
        var actual = Assert.Single(Bars(page, axis, Actual));
        Assert.InRange((sign > 0 ? actual.To : actual.From) / (sign * (double)large), 0.99, 1.01);
    }

    // RptStudio prints its charts in the main report. In an embedded copy a chart of two values,
    // which the report engine would print as one, says that it is not printed.
    [Fact, InvariantCulture]
    public async Task AChartOfTwoValuesInASubreportSaysItIsNotPrinted()
    {
        var child = Placed("Bar", "Sales.Planned", "Sales.Actual");
        var parent = Sales();
        var doc = ReportDocument.Open(parent.InsertControl(new("", Section(parent, "Report header"), "Subreport", "Child", new(0, 0, 9000, 5000))
            { Report = child.SaveDesign(new()) }));
        var rows = Rows();
        var data = JsonSerializer.SerializeToElement(new { rows = rows.GetProperty("rows"), subreports = new { Child = rows.GetProperty("rows") } });
        Assert.Contains("Not printed: RptStudio prints this chart in the main report only.", Text(await Print(doc, data)));
        var sub = Assert.Single(doc.Layout.Subreports);
        var chart = sub.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Chart");
        var sheet = doc.InspectFormat(new(sub.Id, chart.FormatIndex!.Value) { ChartExpert = true }).Properties.ToDictionary(p => p.Key);
        Assert.Equal("Not printed in a subreport", sheet["ChartPrinting"].Value);
        Assert.False(sheet.ContainsKey("ChartCategory"));
        var target = new FormatTarget(sub.Id, chart.FormatIndex!.Value) { ChartExpert = true };
        var error = Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("ChartSummary2", "Average")])));
        Assert.Equal("RptStudio changes a chart's type and data in the main report only.", error.Message);

        // Opened on demand, the subreport prints as a report of its own, and RptStudio draws the chart.
        var placement = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.SubreportId == sub.Id);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new FormatTarget("", placement.FormatIndex!.Value), [new("OnDemand", "true")])));
        sheet = doc.InspectFormat(new(sub.Id, chart.FormatIndex!.Value) { ChartExpert = true }).Properties.ToDictionary(p => p.Key);
        Assert.Equal("Printed by RptStudio", sheet["ChartPrinting"].Value);
    }

    // Where the record selection cannot be applied, or there are no records, a chart of one value
    // does not fall back to the report engine, which would draw a missing value as zero.
    [Fact, InvariantCulture]
    public void AChartOfOneValueSaysWhyItIsNotDrawn()
    {
        var doc = Placed("Bar", "Sales.Planned");
        var report = Majorsilence.Crystal.Parser.RptParser.Parse(new MemoryStream(doc.SaveDesign(new()))).Report!;
        report.RecordSelectionFormula = "{Sales.Region} = \"North\"";
        var (rdl, _) = RdlCulture.Convert(() => Majorsilence.Crystal.Runtime.RenderPrep.ConvertWithSubreports(report, omitConnections: true,
            keyedDescriptions: true, rowSentinel: true));
        Assert.Contains("<Filters>", rdl);
        var rows = new System.Data.DataTable();
        foreach (var column in new[] { "Sales.Region", "Sales.Quarter" }) rows.Columns.Add(column, typeof(string));
        foreach (var column in new[] { "Sales.Planned", "Sales.Actual", "Sales.Forecast" }) rows.Columns.Add(column, typeof(decimal));
        rows.Rows.Add("North", "Q1", 10m, 1m, 1m);
        Assert.Contains("RptStudio cannot apply the record selection to this chart.", PrintAuthoredChart.Apply(report, rdl, rows, doc.Layout, null));
        Assert.Contains("No data to chart.", PrintAuthoredChart.Apply(report, rdl, null, doc.Layout, null));
        Assert.Contains("No data to chart.", PrintAuthoredChart.Apply(report, rdl, rows.Clone(), doc.Layout, null));
    }

    // A chart names a table by its alias; the records may carry the table's own name.
    [Fact]
    public void AChartReadsItsTableUnderTheTablesOwnName()
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/reporting/2016/01/reportdefinition";
        var set = new XElement(ns + "DataSet", new XElement(ns + "Fields",
            new XElement(ns + "Field", new XAttribute("Name", "Amount"), new XElement(ns + "DataField", "OrderLines.Amount"))));
        var rows = new System.Data.DataTable();
        rows.Columns.Add("OrderLines.Amount", typeof(decimal));
        var report = new Majorsilence.Crystal.Model.ReportDefinition();
        report.DataSources.Add(new() { Tables = [new() { Name = "OrderLines", Alias = "Orders" }] });
        report.Fields.Add(new Majorsilence.Crystal.Model.Fields.DatabaseField { Name = "Amount", TableName = "OrderLines", ColumnName = "Amount" });
        Assert.Equal("OrderLines.Amount", PrintAuthoredChart.FieldColumn(report, set, rows, "Orders.Amount")?.ColumnName);
        Assert.Null(PrintAuthoredChart.FieldColumn(report, set, rows, "Payments.Amount"));
    }

    [Fact, InvariantCulture]
    public async Task BarsShowEachSumAndLeaveTheMissingValueOut()
    {
        var page = await Print("Bar");
        // From -30 to 160 in steps of 40.
        var axis = Read(page, -40, 160, 6);
        AssertTicks(page, "-40", "0", "40", "80", "120", "160");
        Assert.Equal([(0, 160), (0, 80), (0, 150)], Bars(page, axis, Planned));
        Assert.Equal([(-30, 0), (0, 125), (0, 60)], Bars(page, axis, Actual).OrderBy(b => b.From).ThenByDescending(b => b.To));
        Assert.Equal([0], Rules(page, axis, Planned));
        string text = Text(page);
        Assert.Contains("Q1 Q2 Q3 Q4", text);
        Assert.Contains("Sum of Planned\nSum of Actual", text);
        Assert.Contains("No value: Sum of Actual for Q4", text);
    }

    [Fact, InvariantCulture]
    public async Task StackedBarsStackAboveAndBelowZero()
    {
        var page = await Print("Stacked bar");
        // The Q1 stack reaches 160 + 125 = 285: from -50 to 300 in steps of 50.
        var axis = Read(page, -50, 300, 8);
        AssertTicks(page, "-50", "0", "300");
        Assert.Equal([(0, 160), (0, 80), (0, 150)], Bars(page, axis, Planned));
        Assert.Equal([(160, 285), (-30, 0), (0, 60)], Bars(page, axis, Actual));
        Assert.Contains("No value: Sum of Actual for Q4", Text(page));
    }

    [Fact, InvariantCulture]
    public async Task PercentBarsDrawOnlyCompleteShares()
    {
        var page = await Print("Percent bar");
        var axis = Read(page, 0, 100, 6);
        AssertTicks(page, "0%", "20%", "100%");
        // Q1: 160 / 285 and 125 / 285. Q3: 0 and 60 / 60.
        Assert.Equal([(0, 56.14)], Bars(page, axis, Planned));
        Assert.Equal([(56.14, 100), (0, 100)], Bars(page, axis, Actual));
        Assert.Equal([0], Rules(page, axis, Planned));
        Assert.Contains("Not drawn as shares: Q2 (a value below zero); Q4 (a value is missing)", Text(page));
    }

    [Fact, InvariantCulture]
    public async Task LinesJoinThePointsAndBreakAtTheMissingValue()
    {
        var page = await Print("Line");
        var axis = Read(page, -40, 160, 6);
        (double X, double Value)[][] Lines(string color) => page.Paths.Where(p => p.IsStroked && Hex(p.StrokeColor) == color)
            .Select(p => p.SelectMany(s => s.Commands).Select(c => c switch
            {
                PdfSubpath.Move m => m.Location, PdfSubpath.Line l => l.To, _ => throw new InvalidDataException(c.GetType().Name)
            }).Select(point => (Math.Round(point.X, 1), Math.Round(axis.Value(point.Y), 2))).ToArray())
            .Where(points => points.Length == 2 && points[0] != points[1]).OrderBy(points => points[0].Item1).ToArray();
        var planned = Lines(Planned);
        Assert.Equal([(160, 80), (80, 0), (0, 150)], planned.Select(l => (l[0].Value, l[1].Value)));
        // Each segment runs from one category's centre to the next.
        double slot = (axis.Right - axis.Left) / 4;
        Assert.Equal(axis.Left + slot / 2, planned[0][0].X, 0.2);
        Assert.All(planned, l => Assert.Equal(slot, l[1].X - l[0].X, 0.2));
        Assert.Equal([(125, -30), (-30, 60)], Lines(Actual).Select(l => (l[0].Value, l[1].Value)));
        Assert.Contains("No value: Sum of Actual for Q4", Text(page));
    }

    [Fact, InvariantCulture]
    public async Task AreasFillFromZeroToEachValue()
    {
        var page = await Print("Area");
        var axis = Read(page, -40, 160, 6);
        double slot = (axis.Right - axis.Left) / 4;
        double X(int c) => axis.Left + slot * (c + 0.5);
        PdfRectangle[] Fills(string color) => page.Paths.Where(p => p.IsFilled && Hex(p.FillColor) == color)
            .Select(p => p.GetBoundingRectangle()!.Value).Where(r => r.Right <= axis.Right).ToArray();
        var planned = Fills(Planned);
        var actual = Fills(Actual);
        // The fill starts at the first category and ends at the last value: Q4 for Planned, Q3 for Actual.
        Assert.Equal(X(0), planned.Min(r => r.Left), 0.1);
        Assert.Equal(X(3), planned.Max(r => r.Right), 0.2);
        Assert.Equal(X(2), actual.Max(r => r.Right), 0.2);
        Assert.Equal(160, axis.Value(planned.Max(r => r.Top)), 0.7);
        Assert.Equal(-30, axis.Value(actual.Min(r => r.Bottom)), 0.7);
        // At Q1 Actual fills 0 to 125 and Planned 125 to 160: the larger area starts where the smaller
        // ends. No two strips overlap, so neither series hides the other.
        var q1Actual = Assert.Single(actual, r => Math.Abs(r.Left - X(0)) < 0.01);
        var q1Planned = Assert.Single(planned, r => Math.Abs(r.Left - X(0)) < 0.01);
        Assert.Equal(0, axis.Value(q1Actual.Bottom), 0.7);
        Assert.Equal(125, axis.Value(q1Actual.Top), 1.0);
        Assert.Equal(125, axis.Value(q1Planned.Bottom), 1.0);
        Assert.Equal(160, axis.Value(q1Planned.Top), 1.0);
        var byLeft = actual.ToLookup(r => Math.Round(r.Left, 2));
        Assert.All(planned, p => Assert.All(byLeft[Math.Round(p.Left, 2)], a => Assert.True(Math.Min(p.Top, a.Top) - Math.Max(p.Bottom, a.Bottom) < 0.01)));
        Assert.Contains("No value: Sum of Actual for Q4", Text(page));
    }

    [Theory, InvariantCulture]
    [InlineData("Pie", 0)]
    [InlineData("Doughnut", 0.5)]
    public async Task EachValueGetsAPieOfItsPositiveShares(string type, double hole)
    {
        var page = await Print(type);
        var palette = new[] { Planned, Actual, "#009470", "#DD581F" };
        var strips = page.Paths.Where(p => p.IsFilled && palette.Contains(Hex(p.FillColor)))
            .Select(p => (Color: Hex(p.FillColor), Box: p.GetBoundingRectangle()!.Value)).Where(s => s.Box.Height < 1).ToArray();
        double middle = (strips.Min(s => s.Box.Left) + strips.Max(s => s.Box.Right)) / 2;
        Dictionary<string, double> Shares(bool left)
        {
            var mine = strips.Where(s => s.Box.Left < middle == left).ToArray();
            double total = mine.Sum(s => s.Box.Width * s.Box.Height);
            return mine.GroupBy(s => s.Color).ToDictionary(g => g.Key, g => g.Sum(s => s.Box.Width * s.Box.Height) / total);
        }
        // Planned: 160, 80 and 150 of 390, and no slice for Q3's zero. Actual: 125 and 60 of 185.
        var planned = Shares(left: true);
        Assert.Equal(3, planned.Count);
        Assert.Equal(160 / 390d, planned[Planned], 0.01);
        Assert.Equal(80 / 390d, planned[Actual], 0.01);
        Assert.Equal(150 / 390d, planned["#DD581F"], 0.01);
        var actual = Shares(left: false);
        Assert.Equal(2, actual.Count);
        Assert.Equal(125 / 185d, actual[Planned], 0.01);
        Assert.Equal(60 / 185d, actual["#009470"], 0.01);
        // A doughnut leaves its middle empty.
        var outer = strips.Where(s => s.Box.Left < middle).ToArray();
        double radius = (outer.Max(s => s.Box.Right) - outer.Min(s => s.Box.Left)) / 2;
        // The strips are half a point apart and overlap a little.
        double area = outer.Sum(s => s.Box.Width * 0.5);
        Assert.Equal(Math.PI * radius * radius * (1 - hole * hole), area, area * 0.02);
        string text = Text(page);
        Assert.Contains("Sum of Planned Sum of Actual (incomplete)", text);
        Assert.Contains("No value: Sum of Actual for Q4", text);
        Assert.Contains("Not drawn, below zero: Sum of Actual for Q2", text);
        Assert.Contains("Q1\nQ2\nQ3\nQ4", text);
    }

    [Fact, InvariantCulture]
    public async Task AChartWithoutRecordsSaysSo()
    {
        var page = await Print("Bar", empty: true);
        Assert.Contains("No data to chart.", Text(page));
        Assert.DoesNotContain(page.Paths, p => p.IsFilled && Hex(p.FillColor) == Planned);
    }

    [Fact]
    public void AChartGoesInTheReportHeaderOrFooter()
    {
        var doc = Sales();
        var details = Chart(doc, "Bar", "Sales.Planned") with { Section = Section(doc, "Details") };
        var error = Assert.Throws<ArgumentException>(() => doc.InsertControl(details));
        Assert.Equal("Place a chart in the main report's report header or report footer.", error.Message);
        var footer = ReportDocument.Open(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned") with { Section = Section(doc, "Report footer") }));
        Assert.Equal("Report footer", footer.Layout.Sections.Single(s => s.Objects.Any(o => o.Kind == "Chart")).Name);
    }
}
