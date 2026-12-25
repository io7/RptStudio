using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.TopNPrintTests;

namespace RptStudio.Tests;

// "All" in the Group Sort Expert: a sort by a summary without an N. Center and North have 70, East 40, West 30 and South 10.
public class GroupSortPrintTests
{
    private const string Amount = "ledger.amount";

    // The regions in the order of the print. No name is in a text of the report.
    private static async Task<string> Order(byte[] report, JsonElement? rows = null, params string[] warnings) =>
        string.Join(" ", (await Lines(report, rows, warnings)).Where(l => char.IsLetter(l[0])));

    private static byte[] Sort(byte[] report, bool lowest = false, string? others = null, int level = 0, string function = "Sum", byte operation = 0, string field = Amount, string? caption = null) =>
        Rank(report, 0, lowest, others, level, function, operation, field, caption: caption);

    [Theory]
    [InlineData(false, null, "Center 70.00 North 70.00 East 40.00 West 30.00 South 10.00")]
    [InlineData(false, "Others", "Center 70.00 North 70.00 East 40.00 West 30.00 South 10.00")]
    [InlineData(true, null, "South 10.00 West 30.00 East 40.00 Center 70.00 North 70.00")]
    public async Task ASortByASummaryPrintsEveryGroupInItsOrder(bool lowest, string? others, string expected)
    {
        Assert.Equal(expected, string.Join(" ", await Lines(Sort(Report(false), lowest, others))));
        Assert.Equal(string.Join(" ", expected.Split(' ').Where(w => char.IsLetter(w[0]))), await Order(Sort(Report(true), lowest, others)));
    }

    [Theory]
    [InlineData("Average", 1, "a b c")] // 40, 30, 3
    [InlineData("Count", 6, "c b a")]
    [InlineData("Maximum", 4, "b a c")]
    [InlineData("Minimum", 5, "a c b")]
    [InlineData("DistinctCount", 9, "b a c")]
    public async Task EachSummarySortsByItsOwnValue(string function, int operation, string expected) =>
        Assert.Equal(expected, await Order(Sort(Report(false), function: function, operation: (byte)operation),
            Rows([("a", 1, 40m), ("b", 2, 58m), ("b", 3, 2m), ("c", 4, 3m), ("c", 5, 3m), ("c", 6, 3m)])));

    [Fact]
    public async Task ASummaryOfAFormulaSortsTheGroups() =>
        Assert.Equal("South West East Center North", await Order(Sort(Script(Report(false), "Turned", "-{ledger.amount}"), field: "@Turned")));

    [Fact]
    public async Task ASortWhoseSummaryIsKnownOnlyInPrintSaysThatItKeepsTheOrder()
    {
        string all = await Order(Report(false));
        Assert.Equal(all, await Order(Sort(Report(false), caption: "Sum of elsewhere"), null,
            "Group 1 ({ledger.region}) prints in its own order: RptStudio cannot calculate the summary that sorts it."));
    }

    // North has the ids 1 and 2 with 10 and 20, South 3 and 4 with 25 and 26, and West only 5.
    [Theory]
    [InlineData(null, 0, "North 2 20.00 1 10.00 30.00 South 4 26.00 3 25.00 51.00 West 5 1.00 1.00")]
    [InlineData(0, null, "South 3 25.00 4 26.00 51.00 North 1 10.00 2 20.00 30.00 West 5 1.00 1.00")]
    [InlineData(0, 0, "South 4 26.00 3 25.00 51.00 North 2 20.00 1 10.00 30.00 West 5 1.00 1.00")]
    [InlineData(1, 0, "South 4 26.00 3 25.00 51.00")]
    [InlineData(0, 1, "South 4 26.00 51.00 North 2 20.00 30.00 West 5 1.00 1.00")]
    public async Task ASortCountsWithinTheGroupAroundIt(int? outer, int? inner, string expected)
    {
        byte[] report = ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        if (outer is { } first) report = Rank(report, first);
        if (inner is { } second) report = Rank(report, second, level: 1);
        var rows = Rows([("North", 1, 10m), ("North", 2, 20m), ("South", 3, 25m), ("South", 4, 15m), ("South", 4, 11m), ("West", 5, 1m)]);
        Assert.Equal(expected, string.Join(" ", await Lines(report, rows)));
    }

    [Theory]
    [InlineData("Sum({ledger.amount}, {ledger.region}) < 70", "East West South")]
    [InlineData("GroupName({ledger.region}) <> \"Center\"", "North East West South")]
    [InlineData("GroupNumber <> 1", "North East West South")]
    public async Task AGroupSelectionLeavesItsGroupsOutOfTheSort(string selection, string expected) =>
        Assert.Equal(expected, await Order(Sort(Select(Report(false), "Group selection", selection))));

    [Fact]
    public async Task TheTotalsOfTheReportStayTheSame()
    {
        byte[] report = Report(false);
        foreach (string function in new[] { "Sum", "Average", "Count" }) report = ReportDocument.Open(report).InsertGroupSummary(new(":g0", Amount, function, WholeReport: true));
        Assert.Equal(["220.00", "36.67", "6.00"], (await Lines(Sort(report)))[^3..]);
    }

    // The running total adds the groups in the order in which they print.
    [Fact]
    public async Task ABalanceAddsTheGroupsInTheOrderOfTheSort() =>
        Assert.Equal("Center 70 North 140 East 180 West 210 South 220", string.Join(" ", string.Join(" ", await Lines(Sort(Whole(Report(false), "Group footer 0",
            "WhilePrintingRecords; Global NumberVar bal; bal := bal + Sum({ledger.amount}, {ledger.region}); ToText(bal, 0)")))).Split(' ').Where(l => !l.Contains('.'))));

    [Fact]
    public async Task ASortOfALinkedSubreportCountsTheRecordsOfEachLink()
    {
        byte[] child = ReportDocument.Open(Report(false)).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        byte[] report = Linked(Sort(Select(child, "Record selection", "{ledger.amount} < {?Key}")));
        Assert.Equal("Center North East West South East West North South", await Order(report, LinkedRows([100, 45])));
    }

    // The groups in original order print as the records come, and the sort needs each value together.
    [Fact]
    public async Task AGroupInOriginalOrderKeepsItAndTheSortSaysSo()
    {
        byte[] report = ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        var rows = Rows([("a", 2, 1m), ("a", 1, 5m), ("a", 2, 3m), ("b", 4, 7m), ("b", 3, 2m)]);
        foreach (byte[] original in new[] { GroupOrderPrintTests.Direct(report, 1, 2), GroupOrderPrintTests.SetOrder(report, "Formula", new() { Formula = "crOriginalOrder" }, 1) })
        {
            string[] lines = await Lines(original, rows);
            Assert.Equal(2, lines.Count(l => l == "2"));
            Assert.Equal(lines, await Lines(Sort(original), rows,
                "Group 1 ({ledger.region}) prints in its own order: RptStudio cannot sort it by a summary in a report with a group in original order."));
        }
    }

    // The order formula of the group itself returns the original order: a prints twice, before and after b.
    [Fact]
    public async Task AGroupWithAnOrderFormulaAndASortKeepsItsOriginalOrder()
    {
        byte[] report = GroupOrderPrintTests.SetOrder(Report(false), "Formula", new() { Formula = "crOriginalOrder" }, 0);
        var rows = Rows([("a", 1, 1m), ("b", 2, 7m), ("a", 3, 5m)]);
        string[] lines = await Lines(report, rows);
        Assert.Equal(2, lines.Count(l => l.StartsWith('a')));
        Assert.Equal(lines, await Lines(Sort(report), rows,
            "Group 1 ({ledger.region}) prints in its own order: RptStudio cannot sort it by a summary in a report with a group in original order."));
    }

    // The formula of the outer group still gives its order when the inner group is in original order: b before a.
    [Fact]
    public async Task AnOrderFormulaDecidesWhereTheSortLeaves()
    {
        byte[] report = ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        report = GroupOrderPrintTests.SetOrder(GroupOrderPrintTests.SetOrder(report, "Formula", new() { Formula = "crDescendingOrder" }), "Formula", new() { Formula = "crOriginalOrder" }, 1);
        var rows = Rows([("a", 2, 1m), ("a", 1, 50m), ("a", 2, 3m), ("b", 4, 7m), ("b", 3, 2m)]);
        string[] lines = await Lines(report, rows);
        Assert.StartsWith("b", lines[0]);
        Assert.Equal(lines, await Lines(Sort(Sort(report), level: 1), rows,
            "Group 1 ({ledger.region}) prints in its own order: RptStudio cannot sort it by a summary in a report with a group in original order.",
            "Group 2 ({ledger.id}) prints in its own order: RptStudio cannot sort it by a summary in a report with a group in original order."));
    }

    // No group prints in original order beside named groups, so the sort stays: b has 7, and a has 3.
    [Fact]
    public async Task ASortStaysBesideNamedGroups()
    {
        byte[] report = ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        report = GroupOrderPrintTests.SetOrder(report, "Formula", new() { Formula = "crOriginalOrder" });
        report = GroupOrderPrintTests.SetOrder(report, "Specified", GroupOrderPrintTests.Named("Together", GroupOrderPrintTests.Group("High", "Greater", "2")), 1);
        Assert.Equal("b The rest a High The rest", await Order(Sort(report), Rows([("a", 1, 1m), ("b", 2, 7m), ("a", 3, 2m)]),
            "Group 1 ({ledger.region}) prints in the order of its summary: RptStudio cannot print the original order in a report with named groups."));
    }

    // The named groups need the link of the subreport, so the inner group prints by its values. The outer one has each value once.
    [Fact]
    public async Task ASortStaysBesideNamedGroupsThatNeedALink()
    {
        byte[] child = ReportDocument.Open(Report(false)).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        child = ReportDocument.Open(Script(child, "Band", "{ledger.amount}")).InsertGroup(new("", "@Band", "Ascending", Amount));
        child = GroupOrderPrintTests.SetOrder(child, "Formula", new() { Formula = "crOriginalOrder" });
        child = GroupOrderPrintTests.SetOrder(child, "Specified", GroupOrderPrintTests.Named("Together", GroupOrderPrintTests.Group("Big", "Equal", "2"), GroupOrderPrintTests.Group("Small", "Equal", "1")), 1);
        child = Script(child, "Band", "If {ledger.amount} > {?Key} / 2 Then 2 Else 1");
        Assert.Equal("b a", await Order(Linked(Sort(Select(child, "Record selection", "{ledger.amount} < {?Key}"))), LinkedRows([10], [("a", 1, 1m), ("b", 2, 7m), ("a", 3, 2m)]),
            "Group 2 ({@Band}) prints in ascending order: its named groups need a value that the main report gives the subreport.",
            "Group 1 ({ledger.region}) prints in the order of its summary: RptStudio cannot print the original order in a report with named groups."));
    }

    // The totals of a, b and c rise, so the lowest first is the order of the names. The print engine draws the chart of a subreport.
    [Fact]
    public async Task AChartOnTheGroupShowsItsGroupsInTheOrderOfTheSort()
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Report(false)).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" })));
        byte[] child = Select(doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer"), "Chart", "Bars", new(0, 400, 7200, 4320))
            { Chart = new("Bar", "ledger.region", [new(Amount)]) }), "Record selection", "{ledger.amount} < {?Key}");
        async Task<byte[]> Bars(byte[] report)
        {
            var print = await PrintedReport.RenderAsync(Linked(report), LinkedRows([100], [("a", 1, 10m), ("b", 2, 20m), ("b", 3, 5m), ("c", 4, 60m)]));
            Assert.Empty(print.Warnings);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(print.Pdf);
            return Assert.Single(pdf.GetPages().SelectMany(p => p.GetImages())).RawBytes.ToArray();
        }
        byte[] ascending = await Bars(child);
        Assert.Equal(ascending, await Bars(Sort(child, lowest: true)));
        Assert.NotEqual(ascending, await Bars(Sort(child)));
    }
}
