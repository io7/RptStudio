using System.Globalization;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.TopNPrintTests;

namespace RptStudio.Tests;

// A top or bottom N that prints the groups past N as one group with a name. Center and North have 70, East 40, West 30 and South 10.
// North has the ids 2 and 5, and each other region has one: South 1, West 3, East 4 and Center 7.
public class GroupOthersPrintTests
{
    private const string Amount = "ledger.amount", Rest = "The rest";

    private static async Task<string> Text(byte[] report, JsonElement? rows = null, params string[] warnings) => string.Join(" ", await Lines(report, rows, warnings));

    private static byte[] Top(byte[] report, int count, bool bottom = false, int level = 0) => Rank(report, count, bottom, Rest, level);

    // A group on the region and one on the id in it.
    private static byte[] Cities(params string[] functions)
    {
        byte[] report = ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        foreach (string function in functions) report = ReportDocument.Open(report).InsertGroupSummary(new(":g0", Amount, function, WholeReport: true));
        return report;
    }

    [Theory]
    [InlineData(2, false, "Center 70.00 North 70.00 The rest 80.00")]
    [InlineData(1, false, "Center 70.00 The rest 150.00")]
    [InlineData(4, false, "Center 70.00 North 70.00 East 40.00 West 30.00 The rest 10.00")]
    [InlineData(5, false, "Center 70.00 North 70.00 East 40.00 West 30.00 South 10.00")]
    [InlineData(9, false, "Center 70.00 North 70.00 East 40.00 West 30.00 South 10.00")]
    [InlineData(2, true, "South 10.00 West 30.00 The rest 180.00")]
    public async Task TheGroupsPastNPrintAsOneWithTheirTotal(int count, bool bottom, string expected) =>
        Assert.Equal(expected, await Text(Top(Report(false), count, bottom)));

    [Fact]
    public async Task TheDetailLinesOfTheOthersKeepTheOrderOfTheirGroups() =>
        Assert.Equal("Center 7.00 70.00 North 2.00 5.00 70.00 The rest 4.00 3.00 1.00 80.00", (await Text(Top(Report(true), 2))));

    // A value of the group with the name of the others is a group of its own.
    [Fact]
    public async Task AGroupWithTheSameNameStaysApart() =>
        Assert.Equal("The rest 70.00 b 40.00 The rest 30.00", await Text(Top(Report(false), 2), Rows([("The rest", 1, 70m), ("b", 2, 40m), ("c", 3, 20m), (null, 4, 10m)])));

    [Theory]
    [InlineData("GroupName({ledger.region}) + '!'", "Center! North! rest!")]
    [InlineData("WhilePrintingRecords; GroupName({ledger.region}) + '!'", "Center! North! rest!")]
    [InlineData("ToText(GroupNumber, 0) + '.'", "1. 2. 3.")]
    [InlineData("ToText(Sum({ledger.amount}, {ledger.region}) / Sum({ledger.amount}) * 100, 1) + '%'", "31{decimal}8% 31{decimal}8% 36{decimal}4%")]
    [InlineData("ToText(Average({ledger.amount}, {ledger.region}), 1) + 'a'", "70{decimal}0a 35{decimal}0a 26{decimal}7a")]
    [InlineData("WhilePrintingRecords; Global NumberVar bal; bal := bal + Sum({ledger.amount}, {ledger.region}); ToText(bal, 0) + 'b'", "70b 140b 220b")]
    [InlineData("ToText(Maximum({ledger.id}, {ledger.region}), 0) + 'm'", "7m 5m 4m")]
    public async Task AFormulaReadsTheOthersAsOneGroup(string formula, string expected)
    {
        // The last character marks the words of the formula.
        string text = await Text(Top(Whole(Report(false), "Group footer 0", formula), 2));
        expected = expected.Replace("{decimal}", NumberFormatInfo.CurrentInfo.NumberDecimalSeparator);
        Assert.Equal(expected, string.Join(" ", text.Split(' ').Where(w => w[^1] == expected[^1])));
    }

    // The engine counts the groups before they print. The ids are 7 (70), 5 (50), 4, 3, 2 and 1 (10).
    [Fact]
    public async Task TheOthersOfAGroupOnANumberAreCountedAsOne()
    {
        string text = await Text(Select(Top(Report(false, "ledger.id"), 1), "Group selection", "{ledger.id} <> 5"));
        Assert.Equal(await Text(Top(Report(false, "ledger.id"), 1), Rows([("a", 1, 10m), ("a", 2, 20m), ("a", 3, 30m), ("a", 4, 40m), ("a", 7, 70m)])), text);
        Assert.EndsWith("70.00 The rest 100.00", text);
    }

    // The name in a text, and the field itself, which has the value of a record. South is the last of the others.
    [Fact]
    public async Task ATextNamesTheOthersAndTheFieldShowsAValue()
    {
        var doc = ReportDocument.Open(Report(false));
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        doc = ReportDocument.Open(doc.InsertControl(new("", footer, "Text", "Ends", new(5000, 0, 2400, 240), "Ends {Group #1 Name}")));
        string text = await Text(Top(doc.InsertControl(new("", footer, "Field", "Own", new(8000, 0, 1500, 240)) { Binding = "ledger.region" }), 2));
        foreach (string expected in new[] { "Ends Center", "Ends North", "Ends The rest" }) Assert.Contains(expected, text);
        Assert.Equal(1, text.Split("South").Length - 1);
        Assert.DoesNotContain("Ends South", text);
    }

    // A group on a number or a date prints its name as the same group does without an N.
    [Fact]
    public async Task ANumberAndADateKeepTheirFormatBesideTheOthers()
    {
        string[] all = await Lines(Report(false, "ledger.id")), top = await Lines(Top(Report(false, "ledger.id"), 2));
        Assert.Equal([.. all[^2..], .. all[^4..^2], Rest, "100.00"], top);

        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalStamps.rpt")));
        byte[] report = doc.InsertGroup(new("", "customer.since_date", "Ascending", "customer.customer_id") { Interval = "Monthly" });
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["rows"] = new[] { (4, "2026-01-05"), (5, "2026-02-05"), (3, "2026-02-08"), (6, "2026-03-05") }
            .Select(r => new Dictionary<string, object?> { ["customer.customer_id"] = r.Item1, ["customer.since_date"] = r.Item2 + "T00:00:00" }) });
        string Month(int month) => new DateTime(2026, month, 1).ToString(PrintGroupNames.MonthlyPattern, System.Globalization.CultureInfo.InvariantCulture);
        string[] months = await Lines(Rank(report, 1, field: "customer.customer_id", others: Rest), rows);
        Assert.Contains(Month(2), months);
        Assert.Contains(Rest, months);
        Assert.DoesNotContain(Month(1), months);
        Assert.DoesNotContain(Month(3), months);
    }

    [Theory, InvariantCulture]
    [InlineData("Monthly", Rest, "2/2026")]
    [InlineData("Daily", Rest, "2/21/2026")]
    [InlineData("Monthly", "Parts & service", "2/2026")]
    public async Task ATopDateKeepsItsFormatInTheCaptionAndInText(string interval, string others, string expected)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalStamps.rpt")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.since_date", "Ascending", "customer.customer_id") { Interval = interval }));
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        byte[] report = doc.InsertControl(new("", footer, "Text", "Label", new(5000, 0, 4200, 240), "Period {Group #1 Name}"));
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { (4, "2026-01-05"), (8, "2026-02-21") }
            .Select(r => new Dictionary<string, object?> { ["customer.customer_id"] = r.Item1, ["customer.since_date"] = r.Item2 + "T00:00:00" }) });
        string[] lines = await Lines(Rank(report, 1, field: "customer.customer_id", others: others), rows);
        Assert.Contains(expected, lines);
        Assert.Contains(others, lines);
        string text = string.Join(" ", lines);
        Assert.Contains("Period " + expected, text);
        Assert.Contains("Period " + others, text);
    }

    // A 100, B and C with the id 2 (5 and 6) and C with the id 3 (1). B and C are the others, and their ids 2 are one group.
    [Theory]
    [InlineData(1, null, null, "A 1 100.00 100.00 The rest 2 11.00 3 1.00 12.00 112.00")]
    [InlineData(1, 1, null, "A 1 100.00 100.00 The rest 2 11.00 12.00 112.00")]
    [InlineData(1, -1, null, "A 1 100.00 100.00 The rest 2 11.00 The rest 1.00 12.00 112.00")]
    [InlineData(null, -1, null, "A 1 100.00 100.00 B 2 5.00 5.00 C 2 6.00 The rest 1.00 7.00 112.00")]
    // The total of a region counts an id that the selection leaves out, and the others have only the regions that it keeps.
    [InlineData(1, null, "Sum({ledger.amount}, {ledger.id}) <> 1", "A 1 100.00 100.00 The rest 2 11.00 12.00 112.00")]
    [InlineData(1, null, "{ledger.id} <> 2", "A 1 100.00 100.00 The rest 3 1.00 7.00 112.00")]
    [InlineData(1, null, "Sum({ledger.amount}, {ledger.region}) <> 5", "A 1 100.00 100.00 The rest 2 6.00 3 1.00 7.00 112.00")]
    [InlineData(1, 1, "Sum({ledger.amount}, {ledger.region}) <> 5", "A 1 100.00 100.00 The rest 2 6.00 7.00 112.00")]
    public async Task TheGroupsInsideTheOthersAreOneForEachValue(int? outer, int? inner, string? selection, string expected)
    {
        byte[] report = Cities("Sum");
        if (selection != null) report = Select(report, "Group selection", selection);
        if (outer is { } first) report = Top(report, first);
        if (inner is { } second) report = Rank(report, Math.Abs(second), others: second < 0 ? Rest : null, level: 1);
        Assert.Equal(expected, await Text(report, Rows([("A", 1, 100m), ("B", 2, 5m), ("C", 2, 6m), ("C", 3, 1m)])));
    }

    // The selection leaves the id 2 of B (9) out, and keeps that of C (6). One group has both in the others, and its rank and its
    // total count both.
    [Theory]
    [InlineData(null, "2 15.00 3 5.00 4 12.00")]
    [InlineData(0, "2 15.00 4 12.00 3 5.00")]
    [InlineData(1, "2 15.00")]
    public async Task AGroupInsideTheOthersRanksByTheTotalThatItPrints(int? inner, string ids)
    {
        byte[] report = Top(Select(Cities("Sum"), "Group selection", "Sum({ledger.amount}, {ledger.id}) <> 9"), 1);
        if (inner is { } count) report = Rank(report, count, level: 1);
        Assert.Equal($"A 1 100.00 100.00 The rest {ids} 32.00 132.00", await Text(report, Rows([("A", 1, 100m), ("B", 2, 9m), ("B", 3, 5m), ("C", 2, 6m), ("C", 4, 12m)])));
    }

    [Theory]
    [InlineData("GroupName({ledger.region}) <> 'West'", "Center 70.00 The rest 120.00")]
    [InlineData("GroupName({ledger.region}) = 'West'", "West 30.00")]
    [InlineData("Sum({ledger.amount}, {ledger.region}) < 70", "East 40.00 The rest 40.00")]
    [InlineData("GroupNumber <> 1", "North 70.00 The rest 80.00")]
    [InlineData("{ledger.region} <> 'West'", "Center 70.00 The rest 120.00")]
    public async Task TheOthersAreThoseThatAGroupSelectionLeaves(string selection, string expected) =>
        Assert.Equal(expected, await Text(Top(Select(Report(false), "Group selection", selection), 1)));

    // The names put the others last too, so the chart is that of the records with the name of the others.
    [Theory]
    [InlineData("Bar")]
    [InlineData("Pie")]
    public async Task AChartOnTheGroupShowsTheOthersAsOne(string type)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Report(false)).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" })));
        byte[] child = Select(doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer"), "Chart", "Bars", new(0, 400, 7200, 4320))
            { Chart = new(type, "ledger.region", [new(Amount)]) }), "Record selection", "{ledger.amount} < {?Key}");
        async Task<byte[]> Bars(byte[] report, (string?, int, decimal)[] records)
        {
            var print = await PrintedReport.RenderAsync(Linked(report), LinkedRows([100], records));
            Assert.Empty(print.Warnings);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(print.Pdf);
            return Assert.Single(pdf.GetPages().SelectMany(p => p.GetImages())).RawBytes.ToArray();
        }
        (string?, int, decimal)[] all = [("South", 1, 10m), ("North", 2, 70m), ("West", 3, 30m), ("East", 4, 40m), ("Center", 7, 75m)];
        Assert.Equal(await Bars(child, [.. all.Select(r => (r.Item1 is "North" or "Center" ? r.Item1 : Rest, r.Item2, r.Item3))]), await Bars(Top(child, 2), all));
    }

    [Fact]
    public async Task TheOthersOfALinkedSubreportAreThoseOfEachLink()
    {
        byte[] child = ReportDocument.Open(Report(false)).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        byte[] report = Linked(Top(Select(child, "Record selection", "{ledger.amount} < {?Key}"), 1));
        // North has only its 20 below 45.
        Assert.Equal("Center 70.00 The rest 150.00 East 40.00 The rest 60.00", await Text(report, LinkedRows([100, 45])));
    }

    // Up (North and South) has 80, East 40, West 30 and Center 70.
    [Theory]
    [InlineData("Separate", 1, "Up 80.00 The rest 140.00")]
    [InlineData("Separate", 2, "Up 80.00 Center 70.00 The rest 70.00")]
    [InlineData("Separate", 4, "Up 80.00 Center 70.00 East 40.00 West 30.00")]
    [InlineData("Together", 1, "The rest 140.00 The rest 80.00")]
    [InlineData("Together", 2, "The rest 140.00 Up 80.00")]
    [InlineData("Discard", 1, "Up 80.00")]
    [InlineData("Together", null, "The rest 140.00 Up 80.00")]
    public async Task ANamedGroupCanBeAmongTheFirstN(string others, int? count, string expected)
    {
        byte[] report = GroupOrderPrintTests.SetOrder(Report(false), "Specified", GroupOrderPrintTests.Named(others == "Discard" ? "Separate" : others, GroupOrderPrintTests.Group("Up", "OneOf", "North; South")));
        if (others == "Discard") report = GroupOrderAuthoringTests.WithOthers(report, 1);
        // Without an N the groups have only the order of their totals.
        Assert.Equal(expected, await Text(count is { } n ? Top(report, n) : Rank(report, 0)));
    }
}
