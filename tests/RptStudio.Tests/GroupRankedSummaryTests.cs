using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using RptStudio.VisualStudio;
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

    private static byte[] WithFormula()
    {
        // Two group order formulas precede Adjusted. A different formula follows it.
        byte[] report = ReportDocument.Open(TwoLevels()).SetScript(new("", "Adjusted", "Crystal", "Number", "{sales.amount} * 2 + 1"));
        return ReportDocument.Open(report).SetScript(new("", "Other", "Crystal", "Number", "{sales.amount} + 100"));
    }

    // Hand-calculated formula values: North 5, 5, 5, 11, 11, 17 and South 21.
    [Theory, InvariantCulture]
    [InlineData("Median", null, 13, "8.00 21.00 11.00")]
    [InlineData("Percentile", 75, 14, "14.00 21.00 17.00")]
    [InlineData("NthLargest", 2, 15, "11.00 17.00")]
    [InlineData("NthSmallest", 4, 16, "11.00 11.00")]
    [InlineData("Mode", null, 17, "5.00 21.00 5.00")]
    [InlineData("NthMostFrequent", 2, 18, "11.00 11.00")]
    public async Task BothEditorsRankAFormulaInGroupAndReportFooters(string function, int? parameter, int operation, string expected)
    {
        var doc = ReportDocument.Open(WithFormula());
        int slot = doc.Layout.Scripts.Single(s => s.Name == "Adjusted").Ordinal;
        var web = JsonSerializer.SerializeToElement(doc.Layout, JsonSerializerOptions.Web);
        var source = web.GetProperty("summarySources").EnumerateArray().Single(s => s.GetProperty("source").GetString() == "@Adjusted");
        Assert.True(source.GetProperty("rankedOnly").GetBoolean());
        Assert.True(web.GetProperty("summaryFunctions").EnumerateArray().Single(f => f.GetProperty("name").GetString() == function)
            .GetProperty("ranked").GetBoolean());
        var group = JsonSerializer.SerializeToUtf8Bytes(new { revision = doc.Layout.Revision,
            insertSummary = new { groupId = ":g0", field = "@Adjusted", function, parameter } });
        doc = ReportDocument.Open(JsonSerializer.Deserialize<NativeEdit>(group, NativeEdit.JsonOptions(true))!.Apply(doc));

        var host = EngineJson.Deserialize<TemplateLayout>(JsonSerializer.SerializeToUtf8Bytes(doc.Layout));
        var choice = Assert.Single(host.SummaryFunctions, f => f.Name == function);
        var field = Assert.Single(host.SummarySources, s => s.Source == "@Adjusted" && choice.Takes(s));
        Assert.DoesNotContain(host.SummaryFunctions, f => !f.Ranked && f.Takes(field));
        var total = EngineJson.Serialize(new TemplateWrite
        {
            Revision = host.Revision!,
            InsertSummary = new() { GroupId = ":g0", Field = field.Source, Function = choice.Name, Parameter = parameter, WholeReport = true }
        });
        byte[] saved = JsonSerializer.Deserialize<NativeEdit>(total, NativeEdit.JsonOptions(true))!.Apply(doc);
        var records = TslvReader.ReadAll(Payload(saved)).Where(r => r.Tag == 127).ToArray();
        Assert.Equal([1, 0], records.Select(r => Definition(r).Group));
        Assert.All(records, record =>
        {
            Assert.True(NativeDatabaseFields.Nested(record.Data, 126, out var body));
            var stored = Assert.IsType<NativeSummaryDefinition>(NativeSummaryDefinition.Read(body));
            Assert.Equal(operation, stored.Operation);
            Assert.Equal(parameter ?? 0, stored.Parameter);
            Assert.Equal(new NativeSummaryDefinition.Reference("@Adjusted", 1, slot), stored.Summarized);
            Assert.Equal(new NativeSummaryDefinition.Reference("", 0, ushort.MaxValue), stored.Secondary);
        });
        var rows = Rows([Sales[0], Sales[0], Sales[0], Sales[4], Sales[4], Sales[2], Sales[6]]);
        var print = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(print.Warnings);
        Assert.Equal(expected.Split(' '), Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    [Fact]
    public void OnlyUnambiguousNumericRecordFormulasCanBeRankedAndNeverUsedAsWeights()
    {
        var doc = ReportDocument.Open(WithFormula());
        doc = ReportDocument.Open(doc.SetScript(new("", "City", "Crystal", "String", "{sales.city}")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Later", "Crystal", "Number", "RecordNumber")));
        doc = ReportDocument.Open(doc.SetScript(new("", "BasicValue", "Basic", "Number", "formula = {sales.amount} + 1")));
        foreach (string name in new[] { "Value.Net", "Net-Value", "Net_Value" })
            doc = ReportDocument.Open(doc.SetScript(new("", name, "Crystal", "Number", "{sales.amount}")));
        Assert.Equal(["@Adjusted", "@Other"], doc.Layout.SummarySources.Where(s => s.RankedOnly).Select(s => s.Source));
        foreach (string field in new[] { "@City", "@Later", "@BasicValue", "@Value.Net", "@Net-Value", "@Net_Value", "@Group #1 Order" })
            Assert.Throws<ArgumentException>(() => doc.InsertGroupSummary(new(":g0", field, "Median")));
        foreach (string function in new[] { "Sum", "Count", "Maximum", "WeightedAverage" })
            Assert.Throws<ArgumentException>(() => doc.InsertGroupSummary(new(":g0", "@Adjusted", function)));
        Assert.Throws<ArgumentException>(() => doc.InsertGroupSummary(new(":g0", "sales.amount", "WeightedAverage", SecondaryField: "@Adjusted")));
        Assert.Throws<ArgumentException>(() => doc.InsertGroupSummary(new(":g0", "@Adjusted", "NthSmallest", 0)));
        Assert.Throws<ArgumentException>(() => doc.InsertGroupSummary(new(":g0", "@Adjusted", "Median", PercentageOf: "Report")));
    }

    [Fact]
    public void APlacedRankedSummaryStillNeedsANumberWhenTheFormulaChanges()
    {
        var saved = ReportDocument.Open(WithFormula()).InsertGroupSummary(new(":g0", "@Adjusted", "NthLargest", 2));
        var doc = ReportDocument.Open(saved);
        int slot = doc.Layout.Scripts.Single(s => s.Name == "Adjusted").Ordinal;
        var error = Assert.Throws<ArgumentException>(() =>
            doc.SetScript(new("", "Adjusted", "Crystal", "String", "{sales.city}") { Ordinal = slot }));
        Assert.Contains("needs a number", error.Message);
    }

    [Fact]
    public void AModeWithAStaleCaptionNeedsItsNumericFormulaUntilThePlacementIsDeleted()
    {
        byte[] formula = ReportDocument.Open(TwoLevels()).SetScript(new("", "Double", "Crystal", "Number", "{sales.amount} * 2"));
        var reference = GroupPercentageTests.LastFormula(formula, "@Double");
        const string caption = "Mode of sales.amount";
        var doc = ReportDocument.Open(GroupPercentageTests.Stored(formula, 1, false, caption, 17, summarized: reference));
        var placement = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Binding == caption);
        Assert.Equal("@Double", placement.PrintedSummary?.Definition.Source);
        var change = new ScriptChange("", "Double", "Crystal", "String", "{sales.city}") { Ordinal = reference.Slot };
        Assert.Contains("needs a number", Assert.Throws<ArgumentException>(() => doc.SetScript(change)).Message);

        var removed = ReportDocument.Open(doc.DeleteControl(placement.Id));
        var edited = ReportDocument.Open(removed.SetScript(change));
        Assert.Equal("String", edited.Layout.Scripts.Single(s => s.Name == "Double").ResultType);
    }

    [Theory, InvariantCulture]
    [InlineData("Net-Value", "Net_Value")]
    [InlineData("Net_Value", "Net-Value")]
    public async Task APlacedMedianKeepsItsFormulasPrintName(string name, string twin)
    {
        byte[] formula = ReportDocument.Open(TwoLevels()).SetScript(new("", name, "Crystal", "Number", "{sales.amount} * 2 + 1"));
        var doc = ReportDocument.Open(ReportDocument.Open(formula).InsertGroupSummary(new(":g0", "@" + name, "Median")));
        var add = new ScriptChange("", twin, "Crystal", "Number", "{sales.amount} + 100");
        var error = Assert.Throws<ArgumentException>(() => doc.SetScript(add));
        Assert.Contains("@" + name, error.Message);
        Assert.Contains("same name", error.Message);

        byte[] saved = doc.SetScript(add with { Name = "Other" });
        var print = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(Rows(Sales.Where(s => s.Amount != null))));
        Assert.Empty(print.Warnings);
        // North has 5, 5, 11, 17 and South has 21.
        Assert.Equal(["8.00", "21.00"], Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));

        var reopened = ReportDocument.Open(saved);
        var placement = Assert.Single(reopened.Layout.Sections.SelectMany(s => s.Objects), o => o.Binding == "Median of @" + name);
        var removed = ReportDocument.Open(reopened.DeleteControl(placement.Id));
        Assert.Contains(ReportDocument.Open(removed.SetScript(add)).Layout.Scripts, s => s.Name == twin);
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

    private static byte[] Embed(byte[] report)
    {
        byte[] parent = ReportDocument.CreateBlank();
        var sections = ReportDocument.Open(parent).Layout.Sections;
        int footer = sections.ToList().FindIndex(s => s.Name == "Report footer");
        return ReportDocument.Open(parent).InsertControl(new("", footer, "Subreport", "Sales", new(0, 0, 8000, 600))
        {
            Report = report, ReportName = "Sales.rpt"
        });
    }

    [Fact, InvariantCulture]
    public async Task ASubreportRanksItsOwnFormulaValues()
    {
        var parent = ReportDocument.Open(Embed(WithFormula()));
        var child = Assert.Single(parent.Layout.Subreports);
        Assert.Contains(child.Layout.SummarySources, s => s.Source == "@Adjusted" && s.RankedOnly);
        byte[] saved = parent.InsertGroupSummary(new(child.Id + ":g1", "@Adjusted", "Median"));
        var input = JsonSerializer.SerializeToElement(new
        {
            rows = Array.Empty<object>(),
            subreports = new Dictionary<string, object> { [child.Id] = Rows(Sales.Where(s => s.Amount != null)) }
        });
        var print = await PrintedReport.RenderAsync(saved, input);
        Assert.Empty(print.Warnings);
        Assert.Equal(["5.00", "11.00", "21.00"], Numbers(PrintedReport.ReadPage(print.Pdf, 1).Text));
    }

    [Fact]
    public async Task RankedSummariesPrintInASubreport()
    {
        byte[] parent = Embed(TwoLevels());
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
