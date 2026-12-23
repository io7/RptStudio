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

    private static readonly object[] Rows = new[] { ("North", "Oslo", 120, "2026-01-05"), ("North", "Moss", 30, "2026-01-20"), ("South", "Bergen", 100, "2026-02-03"), ("South", "Voss", 5, "2026-03-01") }
        .Select(r => (object)new Dictionary<string, object> { ["sales.region"] = r.Item1, ["sales.city"] = r.Item2, ["sales.amount"] = r.Item3, ["sales.day"] = "d", ["sales.sold"] = r.Item4 }).ToArray();

    private static byte[] Report(string? selection, string? record = null, string inner = "sales.city")
    {
        byte[] report = ReportDocument.CreateFromTable("sales", [new("region", TableColumnType.Text), new("city", TableColumnType.Text), new("amount", TableColumnType.Number), new("day", TableColumnType.Text)]);
        report = Open(report).SetScript(new("", "Double", "Crystal", "Number", "{sales.amount} * 2"));
        report = new NativeEdit(Open(report).Layout.Revision!, SetParameter: new("", "Create", Definition: new() { Name = "Least", Type = "Number", DefaultValue = "100", Values = [new("100")] })).Apply(Open(report));
        if (inner == "@Double")
            report = Open(report).InsertControl(new("", Open(report).Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "Placed", new(0, 0, 900, 240)) { Binding = "@Double", BindingKind = "Formula" });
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

    private static string[] Preview(byte[] report)
    {
        var doc = Open(report);
        return doc.PreviewCrossTab(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null).Id, Data()).Rows.Select(r => string.Join(" ", r)).ToArray();
    }

    private static async Task<string> Print(byte[] report) =>
        Regex.Replace(PrintedReport.ReadPage((await PrintedReport.RenderAsync(report, JsonSerializer.Deserialize<JsonElement>(Data()))).Pdf, 1).Text, @"\s+", " ");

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

    [Fact]
    public void ASummaryThatCannotBeCalculatedStopsThePreview() =>
        Assert.Contains("median", Assert.Throws<ArgumentException>(() => Preview(Report("Median({sales.amount}, {sales.city}) > 1"))).Message);

    [Fact]
    public async Task AGroupOnAFormulaIsSelectedToo()
    {
        byte[] report = Report("Sum({sales.amount}, {@Double}) >= 100", inner: "@Double");
        const string Expected = "North 120.00 120.00|South 100.00 100.00|Total 220.00 220.00";
        Assert.Equal(Expected.Split('|'), Preview(report));
        Assert.Contains(Expected.Replace('|', ' '), await Print(report));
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
}
