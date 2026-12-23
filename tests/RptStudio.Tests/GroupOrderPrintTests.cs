using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

/// <summary>What Crystal prints for these orders is unmeasured. The order, the names and the choice for the other
/// records follow from the order formula that Crystal stores with them.</summary>
public sealed class GroupOrderPrintTests
{
    internal static readonly (string? Region, int Id, decimal Amount)[] Records =
        [("South", 1, 10m), ("North", 2, 20m), ("West", 3, 30m), ("East", 4, 40m), ("North", 5, 50m), (null, 6, 60m), ("Center", 7, 70m)];

    internal static JsonElement Rows(IEnumerable<(string? Region, int Id, decimal Amount)>? records = null, object? parameters = null) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["rows"] = (records ?? Records).Select(r => new Dictionary<string, object?> { ["ledger.region"] = r.Region, ["ledger.id"] = r.Id, ["ledger.amount"] = r.Amount }),
            ["parameters"] = parameters ?? new { }
        });

    // Prints the group's name and sum, and the id of each record.
    internal static byte[] Report(string field = "ledger.region", string order = "Ascending")
    {
        var report = ReportDocument.CreateFromTable("ledger",
            [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Decimal)]);
        var doc = ReportDocument.Open(report);
        doc = ReportDocument.Open(doc.InsertGroup(new("", field, order, "ledger.amount")));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        return doc.InsertControl(new("", details, "Field", "Id", new(4000, 0, 1500, 240)) { Binding = "ledger.id" });
    }

    internal static byte[] SetOrder(byte[] report, string order, GroupOrderDetails? details = null, int level = 0)
    {
        var doc = ReportDocument.Open(report);
        return doc.SetGroupOrder(new("", doc.Layout.Groups[level].Id, order, details));
    }

    internal static GroupOrderDetails Named(string others, params NamedGroup[] groups) =>
        new() { Named = groups, Others = others, OthersName = others == "Together" ? "The rest" : null };

    internal static NamedGroup Group(string name, string comparison, string value, string? to = null) => new(name, comparison, value) { To = to };

    // Without the page number in front of each line.
    internal static async Task<string[]> Lines(byte[] report, JsonElement? rows = null, params string[] warnings)
    {
        var printed = await PrintedReport.RenderAsync(report, rows ?? Rows());
        Assert.Equal(warnings, printed.Warnings);
        return RunningTotalPrintTests.Lines(printed.Pdf).Select(line => line[(line.IndexOf(' ') + 1)..]).ToArray();
    }

    private static byte[] Script(byte[] report, string name, string text)
    {
        var doc = ReportDocument.Open(report);
        return doc.SetScript(new("", name, "Crystal", "Auto", text) { Ordinal = doc.Layout.Scripts.SingleOrDefault(s => s.Name == name)?.Ordinal });
    }

    private static byte[] Place(byte[] report, string section, string binding, string kind, int x = 6000)
    {
        var doc = ReportDocument.Open(report);
        int index = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(section, StringComparison.OrdinalIgnoreCase));
        return doc.InsertControl(new("", index, "Field", "Placed" + doc.Layout.Sections.Sum(s => s.Objects.Count), new(x, 0, 1500, 240)) { Binding = binding, BindingKind = kind });
    }

    private static readonly GroupOrderDetails Regions = Named("Together", Group("Near", "OneOf", "South; West"), Group("North", "Equal", "North"));

    [Fact]
    public async Task NamedGroupsPrintInTheirOwnOrderAndTheOthersTogetherLast()
    {
        Assert.Equal(["Near", "1.00", "3.00", "40.00", "North", "2.00", "5.00", "70.00", "The rest", "4.00", "6.00", "7.00", "170.00"],
            await Lines(SetOrder(Report(), "Specified", Regions)));
    }

    [Fact]
    public async Task TheOthersKeepTheirOwnGroupsAfterTheNamedOnes()
    {
        Assert.Equal(["South and west", "1.00", "3.00", "40.00", "6.00", "60.00", "Center", "7.00", "70.00", "East", "4.00", "40.00", "North", "2.00", "5.00", "70.00"],
            await Lines(SetOrder(Report(), "Specified", Named("Separate", Group("South and west", "OneOf", "South; West")))));
    }

    [Fact]
    public async Task ANumberThatKeepsItsOwnGroupSortsAndPrintsAsANumber()
    {
        var rows = Rows([("a", 10, 1m), ("b", 9, 2m), ("c", 100, 3m), ("d", 9, 4m)]);
        var own = await Lines(SetOrder(Report("ledger.id"), "Specified", Named("Separate", Group("Hundred", "GreaterOrEqual", "100"))), rows);
        var plain = await Lines(Report("ledger.id"), rows);
        Assert.Equal(["Hundred", .. plain[^3..][1..], .. plain[..^3]], own);
        Assert.Equal(["9", "9.00", "9.00", "6.00", "10", "10.00", "1.00"], plain[..^3]);
    }

    [Fact]
    public async Task TheFirstConditionDecidesAndAGroupWithoutRecordsDoesNotPrint()
    {
        Assert.Equal(["Starts with N", "2.00", "5.00", "70.00", "Any north or south", "1.00", "10.00", "The rest", "3.00", "4.00", "6.00", "7.00", "200.00"],
            await Lines(SetOrder(Report(), "Specified", Named("Together", Group("Nobody", "Equal", "Atlantis"), Group("Starts with N", "StartsWith", "N"),
                Group("Any north or south", "OneOf", "North; South")))));
        // Every record has a named group, so the group for the others does not print either.
        Assert.Equal(["All", "1.00", "10.00"], await Lines(SetOrder(Report(), "Specified", Named("Together", Group("All", "Like", "*"))), Rows([("South", 1, 10m)])));
    }

    [Fact]
    public async Task ANamedGroupCanHaveTheTextOfAnotherValue()
    {
        // The record with the value North keeps its own group beside the named group with that name.
        Assert.Equal(["North", "1.00", "10.00", "North", "2.00", "20.00"],
            await Lines(SetOrder(Report(), "Specified", Named("Separate", Group("North", "Equal", "South"))), Rows([("South", 1, 10m), ("North", 2, 20m)])));
    }

    [Theory]
    [InlineData("Discard")]
    [InlineData("Together")]
    public async Task DiscardedRecordsDoNotPrint(string others)
    {
        var report = SetOrder(Report(), "Specified", Regions);
        if (others == "Discard") report = GroupOrderAuthoringTests.WithOthers(report, 1);
        Assert.Equal(others, ReportDocument.Open(report).Layout.Groups[0].OrderDetails!.Others);
        Assert.Equal(others == "Discard" ? 8 : 13, (await Lines(report)).Length);
    }

    [Fact]
    public async Task FormulasFindTheNamedGroupByItsField()
    {
        var report = SetOrder(Report(), "Specified", Regions);
        report = Script(report, "Share", "Sum({ledger.amount}, {ledger.region}) / Sum({ledger.amount}) * 100");
        report = Script(report, "Title", "WhilePrintingRecords; UpperCase(GroupName({ledger.region}))");
        report = Place(Place(report, "Group footer", "@Share", "Formula"), "Group footer", "@Title", "Formula", 8000);
        var lines = await Lines(report);
        Assert.Equal(["40.00 14.29 NEAR", "70.00 25.00 NORTH", "170.00 60.71 THE REST"], lines.Where(l => l.Any(char.IsUpper) && l.Contains('.')));
    }

    [Fact]
    public async Task RunningTotalsAndGroupSelectionFollowTheNamedGroups()
    {
        var report = SetOrder(Report(), "Specified", Regions);
        report = ReportDocument.Open(report).InsertRunningTotal(new("", "PerGroup", "ledger.id", "Sum") { Reset = new() { Group = 1 } });
        report = ReportDocument.Open(report).InsertRunningTotal(new("", "Groups", "ledger.id", "Count") { Evaluate = new() { Group = 1 } });
        report = Place(Place(report, "Details", "#PerGroup", "Running total"), "Details", "#Groups", "Running total", 8000);
        Assert.Equal(["Near", "1.00 1.00 1", "3.00 4.00 1", "40.00", "North", "2.00 2.00 2", "5.00 7.00 2", "70.00", "The rest", "4.00 4.00 3", "6.00 10.00 3", "7.00 17.00 3", "170.00"],
            await Lines(report));

        var doc = ReportDocument.Open(SetOrder(Report(), "Specified", Regions));
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Group selection");
        report = doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "Sum({ledger.amount}, {ledger.region}) < 100") { Ordinal = selection.Ordinal, Kind = selection.Kind });
        Assert.Equal(["Near", "1.00", "3.00", "40.00", "North", "2.00", "5.00", "70.00"], await Lines(report));
    }

    [Fact]
    public async Task AnInnerGroupStartsAgainInEachNamedGroup()
    {
        var doc = ReportDocument.Open(Report());
        var report = doc.InsertGroup(new("", "ledger.amount", "Descending"));
        var rows = Rows([("South", 1, 10m), ("West", 2, 10m), ("West", 3, 20m), ("East", 4, 10m)]);
        Assert.Equal(["Near", "20", "3.00", "10", "1.00", "2.00", "40.00", "The rest", "10", "4.00", "10.00"], await Lines(SetOrder(report, "Specified", Regions), rows));
        // And a named group can sit inside an ordinary one.
        var inner = SetOrder(report, "Specified", Named("Together", Group("Ten", "Equal", "10")), level: 1);
        Assert.Equal(["East", "Ten", "4.00", "10.00", "South", "Ten", "1.00", "10.00", "West", "Ten", "2.00", "The rest", "3.00", "30.00"], await Lines(inner, rows));
    }

    [Fact]
    public async Task AFormulaGroupAndASubreportHaveNamedGroups()
    {
        var report = ReportDocument.CreateFromTable("ledger",
            [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Decimal)]);
        report = Script(report, "Age", "{ledger.amount} / 10");
        var doc = ReportDocument.Open(report);
        doc = ReportDocument.Open(doc.InsertGroup(new("", "@Age", "Ascending", "ledger.amount")));
        report = SetOrder(doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "Id", new(4000, 0, 1500, 240)) { Binding = "ledger.id" }),
            "Specified", Named("Together", Group("Old", "Greater", "4"), Group("New", "Between", "0", "2.5")));
        string[] expected = ["Old", "5.00", "6.00", "7.00", "180.00", "New", "1.00", "2.00", "30.00", "The rest", "3.00", "4.00", "70.00"];
        Assert.Equal(expected, await Lines(report));

        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Integer)]));
        int header = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header");
        var whole = parent.InsertControl(new("", header, "Subreport", "Sub", new(0, 0, 9000, 300)) { Report = report, ReportName = "Sub.rpt" });
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["rows"] = Array.Empty<object>(),
            ["subreports"] = new Dictionary<string, object?> { ["Sub.rpt"] = Rows().GetProperty("rows") } });
        Assert.Equal(expected, await Lines(whole, rows));
    }

    [Fact]
    public async Task AChartOnTheGroupHasOneBarForEachNamedGroupInTheirOrder()
    {
        var doc = ReportDocument.Open(Report());
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        var report = doc.InsertControl(new("", footer, "Chart", "Regions", new(0, 0, 9000, 5000)) { Chart = new("Bar", "ledger.region", [new("ledger.amount")]) });
        // Tag 284 says that the chart takes the instances of the first group, not the records.
        var payload = ParameterAuthoringTests.Payload(report);
        int source = TslvReader.ReadAll(payload).Single(r => r.Tag == 284).StreamOffset + 8;
        payload[source + 2] = unchecked((byte)(1 ^ 284));
        payload[source + 3] = unchecked((byte)(0 ^ 284));
        report = NativeReportFixture.ReplaceContents(report, "", envelope => ContentsCodec.Encode(payload, envelope));

        async Task<byte[]> Bars(byte[] file, JsonElement rows)
        {
            var printed = await PrintedReport.RenderAsync(file, rows);
            Assert.Empty(printed.Warnings);
            using var pdf = PdfDocument.Open(printed.Pdf);
            return Assert.Single(pdf.GetPages().SelectMany(p => p.GetImages())).RawBytes.ToArray();
        }
        var near = Group("Near", "OneOf", "South; West");
        var rest = Group("Rest", "NotEqual", "South");
        // A record without a region belongs to no named group.
        var records = Records.Where(r => r.Region != null).ToArray();
        var plain = await Bars(report, Rows(records.Select(r => (r.Region is "South" or "West" ? "Near" : (string?)"Rest", r.Id, r.Amount))));
        Assert.Equal(plain, await Bars(SetOrder(report, "Specified", Named("Together", near, rest)), Rows(records)));
        Assert.Equal(plain, await Bars(SetOrder(report, "Specified", Named("Together", near) with { OthersName = "Rest" }), Rows(records)));
        // The same two bars the other way round.
        var turned = SetOrder(report, "Specified", Named("Together", Group("Rest", "Formula", "Not ({ledger.region} in [\"South\", \"West\"])"), near));
        Assert.NotEqual(plain, await Bars(turned, Rows(records)));
    }

    [Theory]
    [InlineData(0, "Center East North South West")]
    [InlineData(1, "West South North East Center")]
    [InlineData(2, "South North West East North Center")]
    public async Task AFormulaDecidesTheOrder(int order, string expected)
    {
        var report = ReportDocument.Open(Report()).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Sort", Type = "Number" }));
        report = Script(report, "Choice", "If {?Sort} = 2 Then crOriginalOrder Else {?Sort}");
        report = SetOrder(report, "Formula", new() { Formula = "// The order of the regions\n{@Choice}" });
        var rows = Rows(Records.Where(r => r.Region != null), new Dictionary<string, object> { ["Sort"] = order });
        Assert.Equal(expected, string.Join(" ", (await Lines(report, rows)).Where(l => char.IsLetter(l[0]))));
    }

    [Theory]
    [InlineData("'down'", "returns the text \"down\". It must return crAscendingOrder, crDescendingOrder or crOriginalOrder.")]
    [InlineData("7", "returns 7. It must return crAscendingOrder, crDescendingOrder or crOriginalOrder.")]
    [InlineData("{ledger.id}", "reads {ledger.id}, which can differ from record to record.")]
    [InlineData("PageNumber * 1", "reads a value that is not known before the report prints.")]
    [InlineData("1 / {?Sort}", "cannot be evaluated: division by zero.")]
    public async Task AFormulaWithoutAnOrderKeepsTheStoredOneAndSaysWhy(string text, string problem)
    {
        var report = ReportDocument.Open(Report(order: "Descending")).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Sort", Type = "Number" }));
        report = SetOrder(Script(report, "Choice", "0"), "Formula", new() { Formula = "{@Choice}", Syntax = "Crystal" });
        report = Script(report, "Choice", text);
        var rows = Rows(Records.Where(r => r.Region != null), new Dictionary<string, object> { ["Sort"] = 0 });
        var lines = await Lines(report, rows, $"Group 1 ({{ledger.region}}) prints in its stored order, descending: its order formula {problem}");
        Assert.Equal("West South North East Center", string.Join(" ", lines.Where(l => char.IsLetter(l[0]))));
    }

    [Fact]
    public async Task AFormulaWithoutAValueKeepsTheStoredOrder()
    {
        var report = ReportDocument.Open(Report()).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Sort", Type = "Number", Optional = true }));
        report = SetOrder(report, "Formula", new() { Formula = "{?Sort}" });
        var lines = await Lines(report, Rows(Records.Where(r => r.Region != null), new Dictionary<string, object?> { ["Sort"] = null }),
            "Group 1 ({ledger.region}) prints in its stored order, ascending: its order formula returns no value. It must return crAscendingOrder, crDescendingOrder or crOriginalOrder.",
            "Parameters: 'Sort' is required and was not supplied; rendered with an empty value");
        Assert.Equal("Center East North South West", string.Join(" ", lines.Where(l => char.IsLetter(l[0]))));
    }
}
