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

    // The print keeps each run of records apart. The preview does not know the runs.
    [Fact]
    public void ThePreviewTellsThatItCannotFollowTheOrderOfTheRecords()
    {
        var layout = Open(Report("Sum({sales.amount}, {@Double}) >= 100", inner: "@Double")).Layout;
        var rows = JsonSerializer.SerializeToElement(Rows).EnumerateArray().ToArray();
        IReadOnlyList<JsonElement> Kept(bool original) => GroupSelectionPreview.Filter(rows, layout with { GroupLevels = [.. layout.GroupLevels.Select(g => g with { Original = original })] }, PrintClock.Read(default, null), null);
        Assert.Equal(2, Kept(false).Count);
        Assert.Contains("the group on @Double follows the order of the records", Assert.Throws<ArgumentException>(() => Kept(true)).Message);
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
