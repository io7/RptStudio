using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class GroupRankedSummaryTests
{
    // Region and city are the two group levels. The values are worked out by hand in the expectations:
    //   North / Alpha   2, 2, 8, null
    //   North / Beta    5
    //   South / Delta   null
    //   South / Gamma   10, null
    // The footers print in this order: Alpha, Beta, North, Delta, Gamma, South, then the report.
    private static readonly (string Region, string City, int? Amount)[] Sales =
    [
        ("North", "Alpha", 2), ("North", "Alpha", 2), ("North", "Alpha", 8), ("North", "Alpha", null),
        ("North", "Beta", 5),
        ("South", "Delta", null),
        ("South", "Gamma", 10), ("South", "Gamma", null)
    ];

    private static byte[] TwoLevels(TableColumnType amount = TableColumnType.Number)
    {
        byte[] bytes = ReportDocument.CreateFromTable("sales",
            [new("region", TableColumnType.Text), new("city", TableColumnType.Text), new("amount", amount)]);
        bytes = ReportDocument.Open(bytes).InsertGroup(new("", "sales.region", "Ascending"));
        return ReportDocument.Open(bytes).InsertGroup(new("", "sales.city", "Ascending"));
    }

    private static Dictionary<string, object?>[] Rows(IEnumerable<(string Region, string City, int? Amount)> sales) =>
        sales.Select(s => new Dictionary<string, object?>
        {
            ["sales.region"] = s.Region, ["sales.city"] = s.City, ["sales.amount"] = s.Amount
        }).ToArray();

    // Each footer gets the calculation and, below it, the record count, which shows where a blank result belongs.
    private static byte[] AddToEveryFooter(byte[] bytes, string scope, string function, int? parameter)
    {
        foreach (var (level, whole) in new[] { (1, false), (0, false), (0, true) })
        {
            string group = scope + ":g" + level;
            bytes = ReportDocument.Open(bytes).InsertGroupSummary(new(group, "sales.amount", function, parameter, whole));
            bytes = ReportDocument.Open(bytes).InsertGroupSummary(new(group, "sales.city", "Count", WholeReport: whole));
        }
        return bytes;
    }

    private static string[] Numbers(string text) => text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(line => char.IsAsciiDigit(line[0])).ToArray();

    // Count counts the city of every record, so null amounts are included.
    private static string[] Expected(params string?[] values)
    {
        int[] counts = [4, 1, 5, 1, 2, 3, 8];
        return values.SelectMany((value, i) => value == null
            ? new[] { counts[i].ToString(System.Globalization.CultureInfo.InvariantCulture) }
            : [value, counts[i].ToString(System.Globalization.CultureInfo.InvariantCulture)]).ToArray();
    }

    public static TheoryData<string, int?, int, string, string?[]> Calculations => new()
    {
        // North holds 2, 2, 5, 8 and the report 2, 2, 5, 8, 10.
        { "Median", null, 13, "Median of sales.amount", ["2.00", "5.00", "3.50", null, "10.00", "10.00", "5.00"] },
        // Rank (N + 1) × 60 / 100: between two ranks the mean of their values.
        { "Percentile", 60, 14, "Pth percentile (P = 60) of sales.amount", ["5.00", "5.00", "5.00", null, "10.00", "10.00", "6.50"] },
        { "NthLargest", 2, 15, "Nth largest (N = 2) of sales.amount", ["2.00", null, "5.00", null, null, null, "8.00"] },
        { "NthSmallest", 3, 16, "Nth smallest (N = 3) of sales.amount", ["8.00", null, "5.00", null, null, null, "5.00"] },
        { "Mode", null, 17, "Mode of sales.amount", ["2.00", "5.00", "2.00", null, "10.00", "10.00", "2.00"] },
        // Equally frequent values rank from the smallest.
        { "NthMostFrequent", 2, 18, "Nth most freq (N = 2) of sales.amount", ["8.00", null, "5.00", null, null, null, "5.00"] }
    };

    [Theory]
    [MemberData(nameof(Calculations))]
    public async Task RankedSummariesPrintForBothGroupLevelsAndTheReport(string function, int? parameter, int operation,
        string caption, string?[] expected)
    {
        byte[] saved = AddToEveryFooter(TwoLevels(), "", function, parameter);

        var layout = ReportDocument.Open(saved).Layout;
        Assert.Equal(3, layout.Sections.SelectMany(s => s.Objects).Count(o => o.Binding == caption));
        var definitions = TslvReader.ReadAll(Payload(saved)).Where(r => r.Tag == 127).Select(Definition)
            .Where(d => d.Operation == operation).ToArray();
        // The trailing word names the group: 2 the inner one, 1 the outer one and 0 the whole report.
        Assert.Equal([2, 1, 0], definitions.Select(d => d.Group));
        Assert.All(definitions, d => Assert.Equal((parameter ?? 0, "sales.amount", "", ushort.MaxValue),
            (d.Parameter, d.Field, d.Second, d.SecondSlot)));

        var print = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(Rows(Sales)));
        Assert.Empty(print.Warnings);
        Assert.Equal(Expected(expected), Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    private static (int Operation, int Parameter, int Group, string Field, string Second, int SecondSlot) Definition(TslvRecord record)
    {
        Assert.True(NativeDatabaseFields.Nested(record.Data, 126, out var body));
        var definition = Assert.IsType<NativeSummaryDefinition>(NativeSummaryDefinition.Read(body));
        return (definition.Operation, definition.Parameter, record.Data[^1], definition.Summarized.Name,
            definition.Secondary.Name, definition.Secondary.Slot);
    }

    [Fact]
    public async Task AWholeNumberColumnGivesTheSameRankedValues()
    {
        byte[] saved = AddToEveryFooter(TwoLevels(TableColumnType.Integer), "", "Median", null);
        var print = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(Rows(Sales)));
        Assert.Empty(print.Warnings);
        Assert.Equal(Expected("2.00", "5.00", "3.50", null, "10.00", "10.00", "5.00"),
            Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    [Fact]
    public async Task AnEmptySelectionPrintsNoRankedValue()
    {
        byte[] saved = TwoLevels();
        saved = ReportDocument.Open(saved).InsertGroupSummary(new(":g0", "sales.amount", "Median", WholeReport: true));
        var print = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(Array.Empty<object>()));
        Assert.Empty(Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    [Fact]
    public async Task RankedSummariesPrintInASubreport()
    {
        byte[] parent = ReportDocument.CreateBlank();
        var sections = ReportDocument.Open(parent).Layout.Sections;
        int footer = sections.ToList().FindIndex(s => s.Name == "Report footer");
        parent = ReportDocument.Open(parent).InsertControl(new("", footer, "Subreport", "Sales", new(0, 0, 8000, 600))
        {
            Report = TwoLevels(), ReportName = "Sales.rpt"
        });
        var child = Assert.Single(ReportDocument.Open(parent).Layout.Subreports);
        parent = AddToEveryFooter(parent, child.Id, "Median", null);

        var reopened = ReportDocument.Open(parent).Layout;
        Assert.Equal(3, Assert.Single(reopened.Subreports).Layout.Sections.SelectMany(s => s.Objects)
            .Count(o => o.Binding == "Median of sales.amount"));
        var input = JsonSerializer.SerializeToElement(new
        {
            rows = Array.Empty<object>(),
            subreports = new Dictionary<string, object> { [child.Id] = Rows(Sales) }
        });
        var print = await PrintedReport.RenderAsync(parent, input);
        Assert.Empty(print.Warnings);
        Assert.Equal(Expected("2.00", "5.00", "3.50", null, "10.00", "10.00", "5.00"),
            Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    // VS Code sends camel case and Visual Studio Pascal case.
    [Theory]
    [InlineData("insertSummary", "groupId", "field", "function", "parameter", "wholeReport")]
    [InlineData("InsertSummary", "GroupId", "Field", "Function", "Parameter", "WholeReport")]
    public void BothEditorsSendTheRankAndTheReportTotal(string edit, string groupId, string field, string function, string parameter,
        string wholeReport)
    {
        var doc = ReportDocument.Open(TwoLevels());
        Assert.True(doc.Layout.CanSummarizeReport);
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["revision"] = doc.Layout.Revision,
            [edit] = new Dictionary<string, object>
            {
                [groupId] = ":g0", [field] = "sales.amount", [function] = "Percentile", [parameter] = 60, [wholeReport] = true
            }
        });
        byte[] saved = JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(versioned: false))!.Apply(doc);

        var footer = ReportDocument.Open(saved).Layout.Sections.Single(s => s.Name == "Report footer");
        Assert.Equal("Pth percentile (P = 60) of sales.amount", Assert.Single(footer.Objects).Binding);
    }

    [Theory]
    [InlineData("Percentile", null)]
    [InlineData("Percentile", -1)]
    [InlineData("Percentile", 101)]
    [InlineData("NthLargest", null)]
    [InlineData("NthSmallest", 0)]
    [InlineData("NthMostFrequent", 65536)]
    [InlineData("Median", 50)]
    [InlineData("Sum", 1)]
    public void ARankOrPercentileOutsideItsRangeIsRefused(string function, int? parameter)
    {
        var doc = ReportDocument.Open(TwoLevels());
        Assert.Throws<ArgumentException>(() => doc.InsertGroupSummary(new(":g0", "sales.amount", function, parameter)));
    }

    [Fact]
    public void RankedSummariesNeedANumberField()
    {
        var doc = ReportDocument.Open(TwoLevels());
        foreach (var function in doc.Layout.SummaryFunctions.Where(f => f.Name is "Median" or "Mode" or "NthMostFrequent"))
            Assert.True(function.NumericOnly);
        Assert.Throws<ArgumentException>(() => doc.InsertGroupSummary(new(":g0", "sales.city", "Mode")));
    }
}
