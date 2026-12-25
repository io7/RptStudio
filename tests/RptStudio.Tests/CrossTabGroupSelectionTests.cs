using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// A cross-tab counts every record that the record selection keeps, in the print and in its preview. The group selection
// chooses only the groups that print.
public sealed class CrossTabGroupSelectionTests
{
    private static ReportDocument Open(byte[] report) => ReportDocument.Open(report);

    private static readonly object[] Rows = new[] { ("North", "Oslo", 120), ("North", "Moss", 30), ("South", "Bergen", 100), ("South", "Voss", 5) }
        .Select(r => (object)new Dictionary<string, object> { ["sales.region"] = r.Item1, ["sales.city"] = r.Item2, ["sales.amount"] = r.Item3, ["sales.day"] = "d" }).ToArray();

    private static byte[] Report(string? selection, string? record = null, string inner = "sales.city")
    {
        byte[] report = ReportDocument.CreateFromTable("sales", [new("region", TableColumnType.Text), new("city", TableColumnType.Text), new("amount", TableColumnType.Number), new("day", TableColumnType.Text)]);
        report = Open(report).SetScript(new("", "Double", "Crystal", "Number", "{sales.amount} * 2"));
        report = Open(report).SetScript(new("", "Text", "Crystal", "String", "CStr({sales.amount}, 0)"));
        report = Open(report).SetScript(new("", "Clock", "Crystal", "Time", "CTime({sales.amount} \\ 10, 0, 0)"));
        report = Open(report).SetScript(new("", "Day", "Crystal", "Date", "CDate(2026, If {sales.amount} = 30 Then 5 Else 4, 1)"));
        report = new NativeEdit(Open(report).Layout.Revision!, SetParameter: new("", "Create", Definition: new() { Name = "Least", Type = "Number", DefaultValue = "100", Values = [new("100")] })).Apply(Open(report));
        if (inner[0] == '@')
            report = Open(report).InsertControl(new("", Open(report).Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "Placed", new(0, 0, 900, 240)) { Binding = inner, BindingKind = "Formula" });
        report = Open(report).InsertGroup(new("", "sales.region", "Ascending"));
        report = Open(report).InsertGroup(new("", inner, "Ascending"));
        foreach (var (kind, text) in new[] { ("Group selection", selection), ("Record selection", record) })
            if (text != null)
            {
                var slot = Open(report).Layout.Scripts.Single(s => s.Kind == kind);
                report = Open(report).SetScript(new("", slot.Name, "Crystal", "Boolean", text) { Kind = kind, Ordinal = slot.Ordinal });
            }
        return Open(report).InsertCrossTab(new("", Open(report).Layout.Sections.ToList().FindIndex(s => s.Name == "Report header"), "Grid", 0, 0, ["sales.region"], ["sales.day"], "sales.amount"));
    }

    private static string Data() => JsonSerializer.Serialize(new { rows = Rows, parameters = new { Least = 100 } });

    private static string[] Preview(byte[] report, string? data = null)
    {
        var doc = Open(report);
        return doc.PreviewCrossTab(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null).Id, data ?? Data()).Rows.Select(r => string.Join(" ", r)).ToArray();
    }

    private static async Task<string> Print(byte[] report, string? data = null) =>
        Regex.Replace(PrintedReport.ReadPage((await PrintedReport.RenderAsync(report, JsonSerializer.Deserialize<JsonElement>(data ?? Data()))).Pdf, 1).Text, @"\s+", " ");

    private const string Every = "North 150.00 150.00|South 105.00 105.00|Total 255.00 255.00", Unselected = "North 120.00 120.00|South 105.00 105.00|Total 225.00 225.00";

    // The names of the groups that print, which come after the cross-tab in the report header.
    private static string Groups(string print, string grid)
    {
        int at = print.IndexOf(grid.Replace('|', ' '), StringComparison.Ordinal);
        Assert.True(at >= 0, print);
        return print[(at + grid.Length)..].Trim();
    }

    [Theory]
    [InlineData(null, null, "North Moss Oslo South Bergen Voss")]
    [InlineData("Sum({sales.amount}, {sales.city}) >= 100", null, "North Oslo South Bergen")]
    [InlineData("Sum({sales.amount}, {sales.region}) > 120", null, "North Moss Oslo")]
    [InlineData("Sum({@Double}, {sales.city}) >= 240", null, "North Oslo")]
    [InlineData("Sum({sales.amount}, {sales.city}) > {?Least}", null, "North Oslo")]
    [InlineData("Average({sales.amount}, {sales.city}) < 100 and Count({sales.amount}, {sales.region}) = 2", null, "North Moss South Voss")]
    // A summary without a group is the total of the report: 255 of all records, and 225 without Moss.
    [InlineData("Sum({sales.amount}, {sales.city}) > Sum({sales.amount}) * 0.4", null, "North Oslo")]
    [InlineData("Sum({sales.amount}, {sales.region}) > Sum({sales.amount}) * 0.5", "{sales.city} <> \"Moss\"", "North Oslo")]
    [InlineData("Sum({sales.amount}) > 200", null, "North Moss Oslo South Bergen Voss")]
    [InlineData("Maximum({sales.city}, {sales.region}) = Maximum({sales.city})", null, "South Bergen Voss")]
    [InlineData("Maximum({sales.city}, {sales.region}) = \"Oslo\"", null, "North Moss Oslo")]
    [InlineData("Minimum({sales.city}, {sales.region}) = \"Bergen\"", null, "South Bergen Voss")]
    [InlineData("Maximum({@Text}, {sales.region}) = \"5\"", null, "South Bergen Voss")]
    [InlineData("Maximum({@Day}, {sales.region}) = CDate(2026, 5, 1)", null, "North Moss Oslo")]
    [InlineData("Maximum({@Clock}, {sales.region}) > CTime(11, 0, 0)", null, "North Moss Oslo")]
    // The record selection comes first, so a group has the sum of the records that are left.
    [InlineData("Sum({sales.amount}, {sales.region}) < 125", "{sales.city} <> \"Moss\"", "North Oslo South Bergen Voss")]
    [InlineData("Median({sales.amount}, {sales.city}) > 1", null, null)]
    [InlineData("GroupName({sales.city}) = \"Oslo\"", null, "North Oslo")]
    [InlineData("Sum({sales.amount}, {sales.city}) > 1000", null, "")]
    public async Task ACrossTabCountsTheRecordsOfTheGroupsThatDoNotPrint(string? selection, string? record, string? groups)
    {
        byte[] report = Report(selection, record);
        string grid = record == null ? Every : Unselected;
        Assert.Equal(grid.Split('|'), Preview(report));
        if (groups != null) Assert.Equal(groups, Groups(await Print(report), grid));
    }

    // "sales_amount" is a column of its own here, and not another spelling of sales.amount.
    [Theory]
    [InlineData("sales.")]
    [InlineData("")]
    public async Task ASelectionReadsTheColumnThatItNames(string table)
    {
        byte[] report = ReportDocument.CreateFromTable("sales", [new("region", TableColumnType.Text), new("amount", TableColumnType.Number), new("sales_amount", TableColumnType.Number), new("day", TableColumnType.Text)]);
        report = Open(report).InsertGroup(new("", "sales.region", "Ascending"));
        var slot = Open(report).Layout.Scripts.Single(s => s.Kind == "Group selection");
        report = Open(report).SetScript(new("", slot.Name, "Crystal", "Boolean", "Sum({sales.amount}, {sales.region}) >= 100") { Kind = slot.Kind, Ordinal = slot.Ordinal });
        string data = JsonSerializer.Serialize(new { rows = new[] { ("North", 120, 0), ("South", 5, 900) }.Select(r => new Dictionary<string, object>
            { [table + "region"] = r.Item1, [table + "amount"] = r.Item2, [table + "sales_amount"] = r.Item3, [table + "day"] = "d" }) });
        Assert.Equal("North", (await Print(report, data)).Trim());
        // The record selection removes the only row that has the column.
        slot = Open(report).Layout.Scripts.Single(s => s.Kind == "Record selection");
        report = Open(report).SetScript(new("", slot.Name, "Crystal", "Boolean", "{sales.region} <> \"West\"") { Kind = slot.Kind, Ordinal = slot.Ordinal });
        data = JsonSerializer.Serialize(new { rows = new[] {
            new Dictionary<string, object> { [table + "region"] = "North", [table + "sales_amount"] = 900, [table + "day"] = "d" },
            new Dictionary<string, object> { [table + "region"] = "West", [table + "amount"] = 5, [table + "sales_amount"] = 5, [table + "day"] = "d" } } });
        Assert.DoesNotContain("North", await Print(report, data));
    }

    // A named group has the records that its conditions take, not those with one value of the field.
    [Theory]
    [InlineData("Sum({sales.amount}, {sales.region}) > 200", 0, "Both Bergen Moss Oslo Voss")]
    [InlineData("Sum({sales.amount}, {sales.region}) > 120", 1, "North Both")]
    public async Task ACrossTabCountsTheRecordsOfNamedGroups(string selection, int level, string groups)
    {
        byte[] report = GroupOrderPrintTests.SetOrder(Report(selection), "Specified",
            GroupOrderPrintTests.Named("Together", GroupOrderPrintTests.Group("Both", "OneOf", "North; South; Oslo; Moss")), level);
        Assert.Equal(Every.Split('|'), Preview(report));
        Assert.Equal(groups, Groups(await Print(report), Every));
    }

    // The rows can also have a column with the name of the formula. It is another field.
    [Theory]
    [InlineData("\"sales.day\"")]
    [InlineData("\"Double\":1,\"sales.day\"")]
    public async Task AGroupOnAFormulaIsSelectedToo(string day)
    {
        byte[] report = Report("Sum({sales.amount}, {@Double}) >= 100", inner: "@Double");
        string data = Data().Replace("\"sales.day\"", day);
        Assert.Equal(Every.Split('|'), Preview(report, data));
        Assert.Equal("North 240.0 240.00 South 200.0 200.00", Groups(await Print(report, data), Every).Replace(',', '.'));
    }

    // Two numbers that a double cannot tell apart.
    [Fact]
    public async Task ASelectionReadsTheExactNumbers()
    {
        string data = JsonSerializer.Serialize(new { rows = new[] { ("North", 9007199254740992), ("North", 9007199254740993), ("South", 5), ("South", 5) }
            .Select(r => new Dictionary<string, object> { ["sales.region"] = r.Item1, ["sales.city"] = "c", ["sales.amount"] = r.Item2, ["sales.day"] = "d" }) });
        string print = await Print(Report("DistinctCount({sales.amount}, {sales.region}) = 2"), data);
        Assert.EndsWith("North c", print.Trim());
    }

    [Fact]
    public void ThePreviewNeedsNoAnswerForTheGroupSelection()
    {
        byte[] report = Report(null);
        report = new NativeEdit(Open(report).Layout.Revision!, SetParameter: new("", "Create", Definition: new() { Name = "Regions", Type = "String", AllowMultipleValues = true, Optional = true })).Apply(Open(report));
        var slot = Open(report).Layout.Scripts.Single(s => s.Kind == "Group selection");
        report = Open(report).SetScript(new("", slot.Name, "Crystal", "Boolean", "(Not HasValue({?Regions}) Or {sales.region} In {?Regions}) And Count({sales.amount}, {sales.city}) > 0") { Kind = slot.Kind, Ordinal = slot.Ordinal });
        Assert.Equal(Every.Split('|'), Preview(report));
    }

    // Records in the order North, South, North. A group in original order has only the records that follow each other.
    [Theory]
    [InlineData("sales.city", "Sum({sales.amount}, {sales.region}) >= 100", "South Voss North Oslo Moss")]
    [InlineData("sales.city", "Count({sales.amount}, {sales.region}) = 1", "North Oslo")]
    // A group inside it starts again with it.
    [InlineData("sales.city", "Sum({sales.amount}, {sales.city}) = 30", "North Oslo")]
    [InlineData("@Double", "Count({sales.amount}, {@Double}) = 2", "South 105.0 105.00 105.00")]
    public async Task AGroupInOriginalOrderIsOneRunOfRecords(string inner, string selection, string groups)
    {
        byte[] report = GroupOrderPrintTests.Direct(Report(selection, inner: inner), 0, 2);
        string data = JsonSerializer.Serialize(new { rows = new[] { ("North", "Oslo", 30m), ("South", "Voss", 52.5m), ("South", "Voss", 52.5m), ("North", "Oslo", 60m), ("North", "Moss", 40m) }
            .Select(r => new Dictionary<string, object> { ["sales.region"] = r.Item1, ["sales.city"] = r.Item2, ["sales.amount"] = r.Item3, ["sales.day"] = "d" }), parameters = new { Least = 100 } });
        const string Grid = "North 130.00 130.00|South 105.00 105.00|Total 235.00 235.00";
        Assert.Equal(Grid.Split('|'), Preview(report, data));
        Assert.Equal(groups, Groups(await Print(report, data), Grid).Replace(',', '.'));
    }

    // A group inside one in original order starts again with each run too. An order formula changes only its own group.
    [Theory]
    [InlineData(0, "crOriginalOrder", "")]
    [InlineData(1, "crDescendingOrder", "")]
    [InlineData(0, "crDescendingOrder", "North Oslo")]
    public async Task ASelectionFollowsTheOrderOfEachLevel(int level, string order, string groups)
    {
        byte[] report = Report("Sum({sales.amount}, {sales.city}) >= 80");
        report = Open(report).SetScript(new("", "Choice", "Crystal", "Number", "If {?Least} = 100 Then " + order + " Else crAscendingOrder"));
        report = GroupOrderPrintTests.SetOrder(GroupOrderPrintTests.Direct(report, 0, 2), "Formula", new() { Formula = "{@Choice}" }, level);
        string data = JsonSerializer.Serialize(new { rows = new[] { ("Oslo", 30), ("Moss", 10), ("Oslo", 60) }
            .Select(r => new Dictionary<string, object> { ["sales.region"] = "North", ["sales.city"] = r.Item1, ["sales.amount"] = r.Item2, ["sales.day"] = "d" }), parameters = new { Least = 100 } });
        const string Grid = "North 100.00 100.00|Total 100.00 100.00";
        Assert.Equal(Grid.Split('|'), Preview(report, data));
        Assert.Equal(groups, Groups(await Print(report, data), Grid));
    }

    // A report that converts nulls prints a null amount and a zero as one group.
    [Fact]
    public async Task ANullAndAZeroAreOneGroupWhenTheReportConvertsNulls()
    {
        byte[] report = GroupOrderPrintTests.ConvertNulls(Report("Count({sales.city}, {sales.amount}) = 1", inner: "sales.amount"));
        string data = JsonSerializer.Serialize(new { rows = new[] { ("North", (int?)null), ("North", 0), ("South", 5) }
            .Select(r => new Dictionary<string, object?> { ["sales.region"] = r.Item1, ["sales.city"] = "c", ["sales.amount"] = r.Item2, ["sales.day"] = "d" }), parameters = new { Least = 100 } });
        const string Grid = "North 0.00 0.00|South 5.00 5.00|Total 5.00 5.00";
        Assert.Equal(Grid.Split('|'), Preview(report, data));
        Assert.Equal("South 5", Groups(await Print(report, data), Grid));
    }

    // The formula of the order can come to the original order through another formula and a prompt.
    [Fact]
    public async Task ASelectionCalculatesWhatTheOrderFormulaGives()
    {
        byte[] report = Report("Sum({sales.amount}, {sales.region}) >= 100");
        report = Open(report).SetScript(new("", "Choice", "Crystal", "Number", "If {?Least} = 100 Then crOriginalOrder Else crDescendingOrder"));
        report = GroupOrderPrintTests.SetOrder(report, "Formula", new() { Formula = "{@Choice}" }, 0);
        string data = JsonSerializer.Serialize(new { rows = new[] { ("North", 60), ("South", 5), ("North", 60) }
            .Select(r => new Dictionary<string, object> { ["sales.region"] = r.Item1, ["sales.city"] = "c", ["sales.amount"] = r.Item2, ["sales.day"] = "d" }), parameters = new { Least = 100 } });
        const string Grid = "North 120.00 120.00|South 5.00 5.00|Total 125.00 125.00";
        Assert.Equal("", Groups(await Print(report, data), Grid));
        Assert.Equal("North c", Groups(await Print(report, data.Replace("\"Least\":100", "\"Least\":1")), Grid));
    }

    // A group on a column and one on the formula with the same name, in both orders.
    [Theory]
    [InlineData("sales.city", "@City")]
    [InlineData("@City", "sales.city")]
    public void AFormulaAndAColumnWithOneNameAreTwoLevels(string outer, string inner)
    {
        var levels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (field, level) in new[] { (outer, 0), (inner, 1) })
            GroupSelection.Name(levels, field[0] == '@' ? "" : "sales", field.Replace("sales.", ""), level);
        foreach (var (field, level) in new[] { (outer, 0), (inner, 1) })
            foreach (string rule in new[] { $"Sum({{sales.amount}}, {{{field}}}) > 1", $"{{{field}}} = \"Oslo\"" })
                Assert.Equal(level, GroupSelection.Read(rule, levels, new Dictionary<string, ReportFormula>(), null)!.TargetLevel);
    }

    // Crystal's top N chooses the groups that the page shows. The printed cross-tab keeps the records of the others.
    [Fact]
    public async Task ATopNLeavesItsRecordsInTheCrossTab()
    {
        byte[] file = Report(null);
        file = Open(file).InsertControl(new("", Open(file).Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "City", new(0, 0, 2000, 240)) { Binding = "sales.city" });
        var report = RptParser.Parse(new MemoryStream(file)).Report!;
        report.Groups[0].TopN = new GroupTopN { Count = 1, DiscardOthers = true, TableName = "sales", FieldName = "amount", Function = AggregateFunction.Sum };
        var data = PrintData.Read(JsonSerializer.Deserialize<JsonElement>(Data()), report);
        var printed = await ModelPrinter.RenderAsync(report, data, new HashSet<string>(), layout: Open(file).Layout);
        string text = Regex.Replace(PrintedReport.ReadPage(printed.Pdf, 1).Text, @"\s+", " ");
        Assert.Contains("North 150.00 150.00 South 105.00 105.00 Total 255.00 255.00", text);
        Assert.DoesNotContain("Bergen", text);
        Assert.Contains("Oslo", text);
    }

    // The selection keeps the city Moss (30) of North, and all of South (105). North is the top group, because its total is 150.
    // The cross-tab has every record.
    [Fact]
    public async Task ATopNRanksTheGroupsThatTheSelectionKeepsByTheirTotals()
    {
        byte[] file = Report("Sum({sales.amount}, {@Double}) <= 100", inner: "@Double");
        var report = RptParser.Parse(new MemoryStream(file)).Report!;
        report.GroupSelectionFormula = Open(file).Layout.Selections.Group;
        report.Groups[0].TopN = new GroupTopN { Count = 1, DiscardOthers = true, TableName = "sales", FieldName = "amount", Function = AggregateFunction.Sum };
        var data = PrintData.Read(JsonSerializer.Deserialize<JsonElement>(Data()), report);
        var printed = await ModelPrinter.RenderAsync(report, data, new HashSet<string>(), layout: Open(file).Layout);
        string text = Regex.Replace(PrintedReport.ReadPage(printed.Pdf, 1).Text, @"\s+", " ");
        Assert.Contains("North 150.00 150.00 South 105.00 105.00 Total 255.00 255.00", text);
        Assert.EndsWith("60.00", text.Trim());
        Assert.DoesNotContain("200.00", text);
    }
}
