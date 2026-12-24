using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// The preview of a cross-tab counts the records that the printed cross-tab counts.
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

    [Theory]
    [InlineData(null, null, "North 150.00 150.00|South 105.00 105.00|Total 255.00 255.00")]
    [InlineData("Sum({sales.amount}, {sales.city}) >= 100", null, "North 120.00 120.00|South 100.00 100.00|Total 220.00 220.00")]
    [InlineData("Sum({sales.amount}, {sales.region}) > 120", null, "North 150.00 150.00|Total 150.00 150.00")]
    [InlineData("Sum({@Double}, {sales.city}) >= 240", null, "North 120.00 120.00|Total 120.00 120.00")]
    [InlineData("Sum({sales.amount}, {sales.city}) > {?Least}", null, "North 120.00 120.00|Total 120.00 120.00")]
    [InlineData("Average({sales.amount}, {sales.city}) < 100 and Count({sales.amount}, {sales.region}) = 2", null, "North 30.00 30.00|South 5.00 5.00|Total 35.00 35.00")]
    // A summary without a group is the total of the report: 255 of all records, and 225 without Moss.
    [InlineData("Sum({sales.amount}, {sales.city}) > Sum({sales.amount}) * 0.4", null, "North 120.00 120.00|Total 120.00 120.00")]
    [InlineData("Sum({sales.amount}, {sales.region}) > Sum({sales.amount}) * 0.5", "{sales.city} <> \"Moss\"", "North 120.00 120.00|Total 120.00 120.00")]
    [InlineData("Sum({sales.amount}) > 200", null, "North 150.00 150.00|South 105.00 105.00|Total 255.00 255.00")]
    [InlineData("Maximum({sales.city}, {sales.region}) = Maximum({sales.city})", null, "South 105.00 105.00|Total 105.00 105.00")]
    [InlineData("Maximum({sales.city}, {sales.region}) = \"Oslo\"", null, "North 150.00 150.00|Total 150.00 150.00")]
    [InlineData("Minimum({sales.city}, {sales.region}) = \"Bergen\"", null, "South 105.00 105.00|Total 105.00 105.00")]
    [InlineData("Maximum({@Text}, {sales.region}) = \"5\"", null, "South 105.00 105.00|Total 105.00 105.00")]
    [InlineData("Maximum({@Day}, {sales.region}) = CDate(2026, 5, 1)", null, "North 150.00 150.00|Total 150.00 150.00")]
    [InlineData("Maximum({@Clock}, {sales.region}) > CTime(11, 0, 0)", null, "North 150.00 150.00|Total 150.00 150.00")]
    // The record selection comes first, so a group has the sum of the records that are left.
    [InlineData("Sum({sales.amount}, {sales.region}) < 125", "{sales.city} <> \"Moss\"", "North 120.00 120.00|South 105.00 105.00|Total 225.00 225.00")]
    [InlineData("Sum({sales.amount}, {sales.city}) > 1000", null, "Total ")]
    public async Task ThePreviewCountsTheGroupsThatThePrintKeeps(string? selection, string? record, string expected)
    {
        byte[] report = Report(selection, record);
        Assert.Equal(expected.Split('|'), Preview(report));
        if (expected != "Total ") Assert.Contains(expected.Replace('|', ' '), await Print(report));
    }

    [Theory]
    [InlineData("GroupNumber = 1")]
    [InlineData("GroupName({sales.city}) = \"Oslo\"")]
    public void ThePreviewTellsThatItCannotApplyTheSelection(string selection)
    {
        var error = Assert.Throws<ArgumentException>(() => Preview(Report(selection)));
        Assert.Contains("cannot apply the group selection", error.Message);
        Assert.Contains("Print the report", error.Message);
    }

    // "sales_amount" is a column of its own here, and not another spelling of sales.amount.
    [Theory]
    [InlineData("sales.")]
    [InlineData("")]
    public async Task ThePreviewReadsTheColumnThatTheSelectionNames(string table)
    {
        byte[] report = ReportDocument.CreateFromTable("sales", [new("region", TableColumnType.Text), new("amount", TableColumnType.Number), new("sales_amount", TableColumnType.Number), new("day", TableColumnType.Text)]);
        report = Open(report).InsertGroup(new("", "sales.region", "Ascending"));
        var slot = Open(report).Layout.Scripts.Single(s => s.Kind == "Group selection");
        report = Open(report).SetScript(new("", slot.Name, "Crystal", "Boolean", "Sum({sales.amount}, {sales.region}) >= 100") { Kind = slot.Kind, Ordinal = slot.Ordinal });
        report = Open(report).InsertCrossTab(new("", Open(report).Layout.Sections.ToList().FindIndex(s => s.Name == "Report header"), "Grid", 0, 0, ["sales.region"], ["sales.day"], "sales.amount"));
        string data = JsonSerializer.Serialize(new { rows = new[] { ("North", 120, 0), ("South", 5, 900) }.Select(r => new Dictionary<string, object>
            { [table + "region"] = r.Item1, [table + "amount"] = r.Item2, [table + "sales_amount"] = r.Item3, [table + "day"] = "d" }) });
        Assert.Equal(["North 120.00 120.00", "Total 120.00 120.00"], Preview(report, data));
        Assert.Contains("North 120.00 120.00 Total 120.00 120.00", await Print(report, data));
        // The record selection removes the only row that has the column.
        slot = Open(report).Layout.Scripts.Single(s => s.Kind == "Record selection");
        report = Open(report).SetScript(new("", slot.Name, "Crystal", "Boolean", "{sales.region} <> \"West\"") { Kind = slot.Kind, Ordinal = slot.Ordinal });
        data = JsonSerializer.Serialize(new { rows = new[] {
            new Dictionary<string, object> { [table + "region"] = "North", [table + "sales_amount"] = 900, [table + "day"] = "d" },
            new Dictionary<string, object> { [table + "region"] = "West", [table + "amount"] = 5, [table + "sales_amount"] = 5, [table + "day"] = "d" } } });
        Assert.DoesNotContain("North", string.Join('|', Preview(report, data)));
        Assert.DoesNotContain("North", await Print(report, data));
    }

    // A named group has the records that its conditions take, not those with one value of the field.
    [Fact]
    public async Task ThePreviewStopsForAGroupInSpecifiedOrder()
    {
        byte[] Named(string selection, int level) => GroupOrderPrintTests.SetOrder(Report(selection), "Specified",
            GroupOrderPrintTests.Named("Together", GroupOrderPrintTests.Group("Both", "OneOf", "North; South; Oslo; Moss")), level);
        const string All = "North 150.00 150.00|South 105.00 105.00|Total 255.00 255.00";
        byte[] report = Named("Sum({sales.amount}, {sales.region}) > 200", 0);
        Assert.Contains("the group on sales.region is in specified order", Assert.Throws<ArgumentException>(() => Preview(report)).Message);
        Assert.Contains(All.Replace('|', ' '), await Print(report));
        // The selection does not read this one.
        report = Named("Sum({sales.amount}, {sales.region}) > 100", 1);
        Assert.Equal(All.Split('|'), Preview(report));
        Assert.Contains(All.Replace('|', ' '), await Print(report));
    }

    [Fact]
    public void ASummaryThatCannotBeCalculatedStopsThePreview() =>
        Assert.Contains("median", Assert.Throws<ArgumentException>(() => Preview(Report("Median({sales.amount}, {sales.city}) > 1"))).Message);

    // The rows can also have a column with the name of the formula. It is another field.
    [Theory]
    [InlineData("\"sales.day\"")]
    [InlineData("\"Double\":1,\"sales.day\"")]
    public async Task AGroupOnAFormulaIsSelectedToo(string day)
    {
        byte[] report = Report("Sum({sales.amount}, {@Double}) >= 100", inner: "@Double");
        string data = Data().Replace("\"sales.day\"", day);
        const string Expected = "North 120.00 120.00|South 100.00 100.00|Total 220.00 220.00";
        Assert.Equal(Expected.Split('|'), Preview(report, data));
        Assert.Contains(Expected.Replace('|', ' '), await Print(report, data));
    }

    // Two numbers that a double cannot tell apart.
    [Fact]
    public async Task ThePreviewReadsTheExactNumbersThatThePrintReads()
    {
        byte[] report = Report("DistinctCount({sales.amount}, {sales.region}) = 2");
        string data = JsonSerializer.Serialize(new { rows = new[] { ("North", 9007199254740992), ("North", 9007199254740993), ("South", 5), ("South", 5) }
            .Select(r => new Dictionary<string, object> { ["sales.region"] = r.Item1, ["sales.city"] = "c", ["sales.amount"] = r.Item2, ["sales.day"] = "d" }) });
        Assert.StartsWith("North", Preview(report, data)[0]);
        Assert.Equal(2, Preview(report, data).Length);
        string print = await Print(report, data);
        Assert.Contains("North", print);
        Assert.DoesNotContain("South", print);
    }

    // One date or time that the rows write in two ways.
    [Theory]
    [InlineData("2026-01-05", "2026-01-05T00:00:00", false)]
    [InlineData("10:30:00", "2026-01-05T10:30:00", true)]
    public void ThePreviewReadsADateHoweverTheRowsWriteIt(string first, string same, bool time)
    {
        byte[] file = Report("DistinctCount({sales.region}, {sales.region}) = 1");
        var report = RptParser.Parse(new MemoryStream(file)).Report!;
        report.Fields.Add(new DatabaseField { Name = "sold", TableName = "sales", ColumnName = "sold", DataType = "DateTime", TimeOnly = time });
        var layout = Open(file).Layout with { Inputs = new(report), Selections = new("", "DistinctCount({sales.sold}, {sales.region}) = 1") };
        var rows = new[] { ("North", first), ("North", same), ("South", first), ("South", "2026-01-06T11:00:00") }
            .Select(r => JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["sales.region"] = r.Item1, ["sales.sold"] = r.Item2 })).ToArray();
        Assert.Equal(rows[..2], GroupSelectionPreview.Filter(rows, layout, PrintClock.Read(default, null), null));
    }

    [Theory]
    [InlineData("20")]
    [InlineData("null")]
    public async Task TheGeneralAnswerGoesBeforeTheOneThatARowHas(string own)
    {
        byte[] report = Report("Sum({sales.amount}, {sales.city}) > {?Least}");
        string data = Data().Replace("\"sales.city\":\"Moss\"", $"\"?Least\":{own},\"sales.city\":\"Moss\"");
        Assert.Equal(["North 120.00 120.00", "Total 120.00 120.00"], Preview(report, data));
        Assert.Contains("North 120.00 120.00 Total 120.00 120.00", await Print(report, data));
    }

    [Fact]
    public void ThePreviewAsksForAMissingAnswer()
    {
        byte[] report = Report(null);
        report = new NativeEdit(Open(report).Layout.Revision!, SetParameter: new("", "Create", Definition: new() { Name = "Regions", Type = "String", AllowMultipleValues = true, Optional = true })).Apply(Open(report));
        var slot = Open(report).Layout.Scripts.Single(s => s.Kind == "Group selection");
        report = Open(report).SetScript(new("", slot.Name, "Crystal", "Boolean", "(Not HasValue({?Regions}) Or {sales.region} In {?Regions}) And Count({sales.amount}, {sales.city}) > 0") { Kind = slot.Kind, Ordinal = slot.Ordinal });
        Assert.Contains("Supply 'Regions'", Assert.Throws<ArgumentException>(() => Preview(report)).Message);
        Assert.Equal(["South 105.00 105.00", "Total 105.00 105.00"], Preview(report, Data().Replace("\"Least\":100", "\"Least\":100,\"Regions\":[\"South\"]")));
        Assert.Equal(3, Preview(report, Data().Replace("\"Least\":100", "\"Least\":100,\"Regions\":null")).Length);
    }

    // Records in the order North, South, North. A group in original order has only the records that follow each other.
    [Theory]
    [InlineData("sales.city", "Sum({sales.amount}, {sales.region}) >= 100", "North 100.00 100.00|South 105.00 105.00|Total 205.00 205.00")]
    [InlineData("sales.city", "Count({sales.amount}, {sales.region}) = 1", "North 30.00 30.00|Total 30.00 30.00")]
    // A group inside it starts again with it.
    [InlineData("sales.city", "Sum({sales.amount}, {sales.city}) = 30", "North 30.00 30.00|Total 30.00 30.00")]
    [InlineData("@Double", "Count({sales.amount}, {@Double}) = 2", "South 105.00 105.00|Total 105.00 105.00")]
    public async Task AGroupInOriginalOrderIsOneRunOfRecords(string inner, string selection, string expected)
    {
        byte[] report = GroupOrderPrintTests.Direct(Report(selection, inner: inner), 0, 2);
        string data = JsonSerializer.Serialize(new { rows = new[] { ("North", "Oslo", 30m), ("South", "Voss", 52.5m), ("South", "Voss", 52.5m), ("North", "Oslo", 60m), ("North", "Moss", 40m) }
            .Select(r => new Dictionary<string, object> { ["sales.region"] = r.Item1, ["sales.city"] = r.Item2, ["sales.amount"] = r.Item3, ["sales.day"] = "d" }), parameters = new { Least = 100 } });
        Assert.Equal(expected.Split('|'), Preview(report, data));
        Assert.Contains(expected.Replace('|', ' '), await Print(report, data));
    }

    // A group inside one in original order starts again with each run too. An order formula changes only its own group.
    [Theory]
    [InlineData(0, "crOriginalOrder", "30|60")]
    [InlineData(1, "crDescendingOrder", "")]
    [InlineData(0, "crDescendingOrder", "90")]
    public async Task ThePreviewFollowsTheOrderOfEachLevel(int level, string order, string kept)
    {
        byte[] report = Report("Sum({sales.amount}, {sales.city}) >= 80");
        report = Open(report).SetScript(new("", "Choice", "Crystal", "Number", "If {?Least} = 100 Then " + order + " Else crAscendingOrder"));
        report = GroupOrderPrintTests.SetOrder(GroupOrderPrintTests.Direct(report, 0, 2), "Formula", new() { Formula = "{@Choice}" }, level);
        string data = JsonSerializer.Serialize(new { rows = new[] { ("Oslo", 30), ("Moss", 10), ("Oslo", 60) }
            .Select(r => new Dictionary<string, object> { ["sales.region"] = "North", ["sales.city"] = r.Item1, ["sales.amount"] = r.Item2, ["sales.day"] = "d" }), parameters = new { Least = 100 } });
        string printed = await Print(report, data);
        if (order == "crOriginalOrder") Assert.Throws<ArgumentException>(() => Preview(report, data));
        else Assert.Equal(kept == "" ? ["Total "] : [$"North {kept}.00 {kept}.00", $"Total {kept}.00 {kept}.00"], Preview(report, data).Select(l => l.TrimEnd() + (l.TrimEnd() == "Total" ? " " : "")));
        Assert.Equal(kept == "90", printed.Contains("90.00"));
    }

    [Fact]
    public void ThePreviewDoesNotGuessAnOrderThatItCannotRead()
    {
        byte[] report = GroupOrderPrintTests.Direct(Report("Sum({sales.amount}, {sales.city}) >= 80"), 1, 9);
        Assert.NotEmpty(Preview(report, Data()));
        // The unknown order of the group outside does not follow the records.
        Assert.NotEmpty(Preview(GroupOrderPrintTests.Direct(GroupOrderPrintTests.Direct(report, 0, 9), 1, 2), Data()));
        report = Open(report).SetScript(new("", "Choice", "Crystal", "Number", "If {?Least} = 100 Then crAscendingOrder Else crOriginalOrder"));
        report = GroupOrderPrintTests.SetOrder(GroupOrderPrintTests.Direct(report, 0, 2), "Formula", new() { Formula = "{@Choice}" });
        Assert.Contains("cannot read the order of the group on sales.city", Assert.Throws<ArgumentException>(() => Preview(report, Data())).Message);
    }

    [Fact]
    public void ThePreviewTakesATextForAPromptOfANumber() =>
        Assert.Equal(["North 120.00 120.00", "Total 120.00 120.00"], Preview(Report("Sum({sales.amount}, {sales.city}) > {?Least}"), Data().Replace("\"Least\":100", "\"Least\":\"100\"")));

    [Fact]
    public void ThePreviewTakesATextForAPromptThatAGroupFormulaReads()
    {
        string data = Data();
        byte[] report = Report("Sum({sales.amount}, {@Double}) > 100", inner: "@Double");
        report = Open(report).SetScript(new("", "Double", "Crystal", "Number", "If {?Least} = 100 Then 1 Else {sales.amount}") { Ordinal = Open(report).Layout.Scripts.Single(s => s.Name == "Double").Ordinal });
        string[] lines = Preview(report, data);
        Assert.NotEmpty(lines);
        Assert.Equal(lines, Preview(report, data.Replace("\"Least\":100", "\"Least\":\"100\"")));
    }

    // A report that converts nulls prints a null amount and a zero as one group.
    [Fact]
    public async Task ANullAndAZeroAreOneGroupWhenTheReportConvertsNulls()
    {
        byte[] report = GroupOrderPrintTests.ConvertNulls(Report("Count({sales.city}, {sales.amount}) = 1", inner: "sales.amount"));
        string data = JsonSerializer.Serialize(new { rows = new[] { ("North", (int?)null), ("North", 0), ("South", 5) }
            .Select(r => new Dictionary<string, object?> { ["sales.region"] = r.Item1, ["sales.city"] = "c", ["sales.amount"] = r.Item2, ["sales.day"] = "d" }), parameters = new { Least = 100 } });
        Assert.Equal(["South 5.00 5.00", "Total 5.00 5.00"], Preview(report, data));
        Assert.DoesNotContain("North", await Print(report, data));
    }

    // The formula of the order can come to the original order through another formula and a prompt.
    [Fact]
    public async Task ThePreviewCalculatesWhatTheOrderFormulaGives()
    {
        byte[] report = Report("Sum({sales.amount}, {sales.region}) >= 100");
        report = Open(report).SetScript(new("", "Choice", "Crystal", "Number", "If {?Least} = 100 Then crOriginalOrder Else crDescendingOrder"));
        report = GroupOrderPrintTests.SetOrder(report, "Formula", new() { Formula = "{@Choice}" }, 0);
        string data = JsonSerializer.Serialize(new { rows = new[] { ("North", 60), ("South", 5), ("North", 60) }
            .Select(r => new Dictionary<string, object> { ["sales.region"] = r.Item1, ["sales.city"] = "c", ["sales.amount"] = r.Item2, ["sales.day"] = "d" }), parameters = new { Least = 100 } });
        Assert.DoesNotContain("120.00", await Print(report, data));
        Assert.Contains("a formula sets the order of the group on sales.region", Assert.Throws<ArgumentException>(() => Preview(report, data)).Message);
        foreach (string answer in new[] { "1", "\"1\"" })
        {
            string other = data.Replace("\"Least\":100", "\"Least\":" + answer);
            Assert.Equal(["North 120.00 120.00", "Total 120.00 120.00"], Preview(report, other));
            // Also when the group itself is stored in original order.
            Assert.Equal(["North 120.00 120.00", "Total 120.00 120.00"], Preview(GroupOrderPrintTests.Direct(report, 0, 2), other));
            Assert.Contains("120.00", await Print(GroupOrderPrintTests.Direct(report, 0, 2), other));
        }
    }

    [Fact]
    public async Task ThePreviewTellsThatItCannotCalculateTheOrderOfAGroup()
    {
        byte[] report = GroupOrderPrintTests.SetOrder(Report("Sum({sales.amount}, {sales.region}) > 120"), "Formula", new() { Formula = "crOriginalOrder" }, 0);
        Assert.Contains("a formula sets the order of the group on sales.region", Assert.Throws<ArgumentException>(() => Preview(report)).Message);
        Assert.Contains("North 150.00 150.00 Total 150.00 150.00", await Print(report));
        report = GroupOrderPrintTests.SetOrder(Report("Sum({sales.amount}, {sales.region}) > 120"), "Formula", new() { Formula = "crDescendingOrder" }, 0);
        Assert.Equal(["North 150.00 150.00", "Total 150.00 150.00"], Preview(report));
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
        Assert.Equal(0, GroupSelection.Read($"Sum({{sales.amount}}, {{{outer}}}) > 1", levels)!.TargetLevel);
        Assert.Equal(1, GroupSelection.Read($"Sum({{sales.amount}}, {{{inner}}}) > 1", levels)!.TargetLevel);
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

    // The selection comes first, also with a group on a formula: the top group is one that it keeps, and the
    // cross-tab has every record that it keeps.
    [Fact]
    public async Task TheSelectionOnAFormulaComesBeforeTheTopN()
    {
        byte[] file = Report("Sum({sales.amount}, {@Double}) <= 100", inner: "@Double");
        var report = RptParser.Parse(new MemoryStream(file)).Report!;
        report.GroupSelectionFormula = Open(file).Layout.Selections.Group;
        report.Groups[0].TopN = new GroupTopN { Count = 1, DiscardOthers = true, TableName = "sales", FieldName = "amount", Function = AggregateFunction.Sum };
        var data = PrintData.Read(JsonSerializer.Deserialize<JsonElement>(Data()), report);
        var printed = await ModelPrinter.RenderAsync(report, data, new HashSet<string>(), layout: Open(file).Layout);
        string text = Regex.Replace(PrintedReport.ReadPage(printed.Pdf, 1).Text, @"\s+", " ");
        Assert.Contains("North 30.00 30.00 South 105.00 105.00 Total 135.00 135.00", text);
        Assert.Contains("200.00", text);
        Assert.DoesNotContain("60.00", text);
    }
}
