using System.Data;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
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

    // The order that the file itself stores: 0 ascending, 1 descending, 2 original. RptStudio does not write the last one.
    internal static byte[] Direct(byte[] report, int level, byte direction) => NativeReportFixture.ReplaceContents(report, "", stored =>
    {
        byte[] payload = ContentsCodec.Decode(stored);
        var condition = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(payload).Single(r => r.Tag == 229 &&
            r.Data.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes($"@Group #{level + 1} Order")) >= 0);
        condition.ReadMutf8String(0, out int field);
        payload[condition.StreamOffset + 8 + field + 4] = payload[condition.StreamOffset + 8 + field + 5] = (byte)(229 ^ direction);
        return ContentsCodec.Encode(payload, stored);
    });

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

    private static byte[] Script(byte[] report, string name, string text, string type = "Auto")
    {
        var doc = ReportDocument.Open(report);
        return doc.SetScript(new("", name, "Crystal", type, text) { Ordinal = doc.Layout.Scripts.SingleOrDefault(s => s.Name == name)?.Ordinal });
    }

    private static byte[] Select(byte[] report, string text)
    {
        var doc = ReportDocument.Open(report);
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Group selection");
        return doc.SetScript(new("", selection.Name, "Crystal", "Boolean", text) { Ordinal = selection.Ordinal, Kind = selection.Kind });
    }

    private static byte[] Place(byte[] report, string section, string binding, string? kind, int x = 6000)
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

    // The report engine gets a second formula, which looks for the division. It has to read the same total.
    [Theory]
    [InlineData("Details", "100 / Sum({ledger.amount}, {ledger.region})")]
    [InlineData("Details", "WhilePrintingRecords; {ledger.amount} / Sum({ledger.amount}, {ledger.region})")]
    [InlineData("Group footer", "100 / Sum({ledger.amount}, {ledger.region})")]
    public async Task ADivisionByTheTotalOfANamedGroupReadsThatTotal(string section, string formula)
    {
        var report = Place(Script(SetOrder(Report(), "Specified", Regions), "Share", formula), section, "@Share", "Formula");
        // The report has a total of zero, and neither of its groups has.
        Assert.NotEmpty(await Lines(report, Rows([("South", 1, 30m), ("West", 2, 20m), ("North", 3, -50m)])));
        // The first group has a total of zero, and the report has not.
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Lines(report, Rows([("South", 1, 30m), ("West", 2, -30m), ("North", 3, 50m)])));
        Assert.Equal("@Share: Division by zero.", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANumberInATextCountsTwoGroupsWithOneName(bool styled)
    {
        // The record with the value North keeps its own group beside the named group with that name.
        var report = Place(Report(), "Group header", "Group Number", "Special", 9000);
        var doc = ReportDocument.Open(report);
        int header = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group header 0");
        report = doc.InsertControl(new("", header, "Text", "Label", new(6000, 0, 2000, 240), "No. {Group Number}"));
        if (styled)
        {
            var font = new ReportFont("Arial", 10, false, false, false, false);
            report = TextContentTests.Set(ReportDocument.Open(report), "Label", new TextContentParagraph([
                new("No. ", font with { Bold = true }) { Color = "#FF0000" }, new("", font) { FieldKind = "Special", Field = "Group Number", Color = "#000000" }]));
        }
        var lines = await Lines(SetOrder(report, "Specified", Named("Separate", Group("North", "Equal", "South"))), Rows([("South", 1, 10m), ("North", 2, 20m)]));
        Assert.Equal(["North No. 1 1", "North No. 2 2"], lines.Where(l => l.StartsWith("North", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ANumberInATextCountsTwoNumberGroupsWithOneName()
    {
        var doc = ReportDocument.Open(Report("ledger.id"));
        int header = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group header 0");
        var report = doc.InsertControl(new("", header, "Text", "Label", new(6000, 0, 2000, 240), "No. {Group Number}"));
        var lines = await Lines(SetOrder(report, "Specified", Named("Separate", Group("10", "Equal", "20"))), Rows([("a", 20, 1m), ("b", 10, 2m)]));
        Assert.Equal(["10 No. 1", "10 No. 2"], lines.Where(l => l.Contains("No.", StringComparison.Ordinal)));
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

        report = Select(SetOrder(Report(), "Specified", Regions), "Sum({ledger.amount}, {ledger.region}) < 100");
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
    public async Task NamedGroupsThatCrossAPageKeepTheirRecordsAndSums()
    {
        string[] regions = ["East", "South", "North", "West"];
        var records = Enumerable.Range(1, 200).Select(n => ((string?)regions[n % 4], n, 1m)).ToArray();
        var lines = await Lines(SetOrder(Report(), "Specified", Regions), Rows(records));
        IEnumerable<string> Expected(string name, params string[] members) =>
            [name, .. records.Where(r => members.Contains(r.Item1)).Select(r => r.n.ToString("F2", CultureInfo.InvariantCulture)),
                records.Count(r => members.Contains(r.Item1)).ToString("F2", CultureInfo.InvariantCulture)];
        Assert.Equal([.. Expected("Near", "South", "West"), .. Expected("North", "North"), .. Expected("The rest", "East")], lines);
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(SetOrder(Report(), "Specified", Regions), Rows(records))).Pdf);
        Assert.True(pdf.NumberOfPages > 2);
    }

    [Fact]
    public async Task ACrossTabOnTheSameFieldKeepsItsOwnRows()
    {
        var doc = ReportDocument.Open(Report());
        int header = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header");
        var report = doc.InsertCrossTab(new("", header, "Grid", 0, 0, ["ledger.region"], ["ledger.id"], "ledger.amount"));
        var named = SetOrder(report, "Specified", Regions);
        LayoutObject Grid(byte[] file) => ReportDocument.Open(file).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Cross-tab");
        Assert.Equal(JsonSerializer.Serialize(Grid(report).CrossTab), JsonSerializer.Serialize(Grid(named).CrossTab));
        var rows = Rows(Records.Where(r => r.Region != null));
        // Six records in five ordinary groups and in three named ones, each with a header and a footer.
        var ordinary = await Lines(report, rows);
        var specified = await Lines(named, rows);
        Assert.Equal(ordinary[..^16], specified[..^12]);
        Assert.Contains(ordinary[..^16], l => l.StartsWith("Center", StringComparison.Ordinal));
        Assert.Equal("Near", specified[^12]);
    }

    private static byte[] ChartOnTheGroup(string field = "ledger.region")
    {
        var doc = ReportDocument.Open(Report(field));
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        var report = doc.InsertControl(new("", footer, "Chart", "Regions", new(0, 0, 9000, 5000)) { Chart = new("Bar", field, [new("ledger.amount")]) });
        // Tag 284 says that the chart takes the instances of the first group, not the records.
        var payload = ParameterAuthoringTests.Payload(report);
        int source = TslvReader.ReadAll(payload).Single(r => r.Tag == 284).StreamOffset + 8;
        payload[source + 2] = unchecked((byte)(1 ^ 284));
        payload[source + 3] = unchecked((byte)(0 ^ 284));
        return NativeReportFixture.ReplaceContents(report, "", envelope => ContentsCodec.Encode(payload, envelope));
    }

    private static async Task<byte[]> Bars(byte[] file, JsonElement rows)
    {
        var printed = await PrintedReport.RenderAsync(file, rows);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        return Assert.Single(pdf.GetPages().SelectMany(p => p.GetImages())).RawBytes.ToArray();
    }

    [Fact]
    public async Task AChartOnTheGroupHasOneBarForEachNamedGroupInTheirOrder()
    {
        var report = ChartOnTheGroup();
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

    [Fact]
    public async Task AChartKeepsANamedGroupApartFromAValueWithTheSameName()
    {
        var report = SetOrder(ChartOnTheGroup(), "Specified", Named("Separate", Group("North", "Equal", "South")));
        // The named group with 10 comes before the region of the same name with 20. They are not one bar of 30.
        var printed = await Bars(report, Rows([("South", 1, 10m), ("North", 2, 20m)]));
        Assert.NotEqual(await Bars(report, Rows([("South", 1, 30m)])), printed);
        Assert.NotEqual(await Bars(report, Rows([("South", 1, 20m), ("North", 2, 10m)])), printed);
    }

    [Fact]
    public async Task AChartNamesANumberThatKeepsItsOwnGroupAsAnOrdinaryGroup()
    {
        var report = ChartOnTheGroup("ledger.id");
        var rows = Rows([("North", 5, 20m), ("South", 1234, 10m)]);
        // The chart is the one of two groups that a user has named 5 and 1234.
        Assert.Equal(await Bars(SetOrder(report, "Specified", Named("Together", Group("5", "Equal", "5"), Group("1234", "Equal", "1234"))), rows),
            await Bars(SetOrder(report, "Specified", Named("Separate", Group("One", "Equal", "1"))), rows));
    }

    [Theory]
    [InlineData("If {ledger.id} > 100 Then 1 Else 2")]
    [InlineData("{ledger.id} / 2")]
    public async Task ANumberFromAFormulaThatKeepsItsOwnGroupHasTheNameOfAnOrdinaryGroup(string text)
    {
        var doc = ReportDocument.Open(Script(ReportDocument.CreateFromTable("ledger",
            [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Decimal)]), "Band", "{ledger.id}"));
        var ordinary = Script(doc.InsertGroup(new("", "@Band", "Ascending", "ledger.amount")), "Band", text);
        var rows = Rows([("South", 1234, 10m), ("North", 5, 20m)]);
        Assert.Equal(await Lines(ordinary, rows), await Lines(SetOrder(ordinary, "Specified", Named("Separate", Group("None", "Equal", "-1"))), rows));
    }

    [Theory]
    [InlineData(SectionType.GroupFooter, false, "")]
    [InlineData(SectionType.GroupHeader, false, "")]
    [InlineData(SectionType.GroupHeader, true, "")]
    [InlineData(SectionType.GroupHeader, true, " on {Print Date}")]
    [InlineData(SectionType.Details, false, "")]
    public async Task ATextNamesANumberThatKeepsItsOwnGroupAsAnOrdinaryGroup(SectionType section, bool alone, string after)
    {
        var ordinary = Report("ledger.id");
        var rows = Rows([("South", 1234, 10m), ("North", 5, 20m), ("North", 7, 30m)]);
        Assert.Equal(["Total for 5", "Total for 7", "Total for 1234"], await Texts(ordinary));
        Assert.Equal(["Total for Seven", "Total for 5", "Total for 1234"], await Texts(SetOrder(ordinary, "Specified", Named("Separate", Group("Seven", "Equal", "7")))));

        async Task<string[]> Texts(byte[] file) => (await PrintModel(file, rows, report =>
        {
            var band = report.Sections.First(s => s.Type == section);
            // The converter writes a header with one text as a row of a table.
            if (alone) band.Objects.Clear();
            band.Objects.Add(new TextObject { Name = "Total", Text = "Total for {Group #1 Name}" + after, Bounds = new(alone || section != SectionType.GroupHeader ? 0 : 5000, 0, 4000, 240) });
        })).Where(l => l.Contains("Total for", StringComparison.Ordinal)).Select(l => string.Join(' ', l[l.IndexOf("Total", StringComparison.Ordinal)..].Split(' ').Take(3))).ToArray();
    }

    // No record is in the named group, so the report prints what it prints without the order.
    [Theory]
    [InlineData(SectionType.ReportHeader)]
    [InlineData(SectionType.PageHeader)]
    [InlineData(SectionType.GroupHeader)]
    [InlineData(SectionType.Details)]
    [InlineData(SectionType.GroupFooter)]
    [InlineData(SectionType.ReportFooter)]
    [InlineData(SectionType.PageFooter)]
    public async Task ATextInEachBandNamesTheGroupsThatKeepTheirNumbers(SectionType section)
    {
        var ordinary = Report("ledger.id");
        var ordered = SetOrder(ordinary, "Specified", Named("Separate", Group("Never", "Equal", "99999")));
        var rows = Rows([("South", 1234, 10m), ("North", 5, 20m)]);
        foreach (bool alone in new[] { false, true })
            foreach (string[] lines in new string[][] { ["Total for {Group #1 Name}"], ["{Group #1 Name} "], ["\n{Group #1 Name}"], ["{Group #1 Name} / {Group #1 }"], ["Total\n", "{Group #1 Name}"] })
            {
                var printed = await PrintModel(ordinary, rows, Edit);
                Assert.Contains(printed, l => l.Contains(section is SectionType.ReportFooter or SectionType.PageFooter ? "1234" : "5", StringComparison.Ordinal));
                Assert.Equal(printed, await PrintModel(ordered, rows, Edit));

                void Edit(ReportDefinition report)
                {
                    var band = report.Sections.First(s => s.Type == section);
                    if (alone) band.Objects.Clear();
                    band.Objects.Add(new TextObject
                    {
                        // The converter ends the name of a line's box in the same way.
                        Name = "Total_Line1", Text = string.Concat(lines), Bounds = new(alone || section != SectionType.GroupHeader ? 0 : 5000, 0, 4000, 600),
                        // Each line in its own font prints in a box of its own.
                        Runs = lines.Length == 1 ? [] : lines.Select((l, i) => new TextRun(l, "Arial", 14 - 4 * i, false, false, false)).ToArray()
                    });
                }
            }
    }

    [Fact]
    public async Task ATextWithTheWordsOfAnExpressionPrintsAsItIs()
    {
        var report = SetOrder(Report("ledger.id"), "Specified", Named("Separate", Group("Never", "Equal", "99999")));
        var lines = await PrintModel(report, Rows([("South", 5, 10m)]), model => model.Sections.First(s => s.Type == SectionType.PageHeader).Objects
            .Add(new TextObject { Name = "Words", Text = "Fields!RptStudioRecordValue1.Value", Bounds = new(0, 0, 9000, 240) }));
        Assert.Contains("Fields!RptStudioRecordValue1.Value", lines);
    }

    // Prints a report with an edit that RptStudio cannot write.
    private static async Task<string[]> PrintModel(byte[] file, JsonElement rows, Action<ReportDefinition> edit)
    {
        var layout = ReportDocument.Open(file).Layout;
        var report = RptParser.Parse(new MemoryStream(file)).Report!;
        edit(report);
        var originals = new Dictionary<DataRow, JsonElement>();
        var data = PrintData.Read(rows, report, originals);
        var clock = PrintClock.Read();
        var scripts = new Dictionary<ReportDefinition, PrintScripts.RecordFormulaNames>();
        var pending = PrintGroupOrders.Begin(report, layout, data, scripts);
        PrintRecordFormulas.Apply(report, layout, data, originals, clock, scripts);
        Assert.Empty(PrintGroupOrders.Finish(pending));
        var printed = await ModelPrinter.RenderAsync(report, data, new HashSet<string>(), null, clock, layout);
        return RunningTotalPrintTests.Lines(printed.Pdf).Select(l => l[(l.IndexOf(' ') + 1)..]).ToArray();
    }

    [Fact]
    public async Task ATopNInsideNamedGroupsRanksEachOfThem()
    {
        var report = SetOrder(ReportDocument.Open(Report()).InsertGroup(new("", "ledger.id", "Ascending", "ledger.amount")), "Specified", Named("Separate", Group("North", "Equal", "South")));
        // The named group North has the region South. The best id of the region North is another one.
        var rows = Rows([("South", 1, 10m), ("South", 2, 20m), ("North", 3, 5m)]);
        var lines = await PrintModel(report, rows, model => model.Groups[1].TopN = new() { Count = 1, TableName = "ledger", FieldName = "amount" });
        Assert.Equal(["North", "2", "2.00", "20.00", "20.00", "North", "3", "3.00", "5.00", "5.00"], lines);
    }

    [Fact]
    public async Task GroupSelectionKeepsNumbersApartThatPrintTheSame()
    {
        var report = SetOrder(Report("ledger.amount"), "Specified", Named("Separate", Group("Ten", "Equal", "10")));
        report = Select(report, "Count({ledger.id}, {ledger.amount}) > 1");
        var rows = Rows([("South", 1, 1.001m), ("South", 2, 1.002m), ("South", 3, 10m), ("South", 4, 10m)]);
        Assert.Equal(["Ten", "3.00", "4.00", "20.00"], await Lines(report, rows));
        // Two amounts are the same number whatever decimals they are written with, also in an ordinary group.
        rows = Rows([("South", 1, 2.0m), ("South", 2, 2.00m), ("South", 3, 3m)]);
        foreach (var file in new[] { report, Select(Report("ledger.amount"), "Count({ledger.id}, {ledger.amount}) > 1") })
            Assert.Equal(["1.00", "2.00", "4.00"], (await Lines(file, rows))[1..]);
        Assert.Empty(await Lines(Select(Report("ledger.amount"), "DistinctCount({ledger.amount}, {ledger.amount}) > 1"), rows));
    }

    [Fact]
    public async Task ANumberThatKeepsItsOwnGroupIsReadFromTheTableOfTheGroup()
    {
        var doc = ReportDocument.Open(DataSetReportTests.CreateTwoTableReport(Majorsilence.Crystal.Model.TableJoinType.LeftOuter, withGroupAndTotals: false));
        var ordinary = doc.InsertGroup(new("", "Lines.BuyerId", "Ascending", "Lines.Amount"));
        var report = SetOrder(ordinary, "Specified", Named("Separate", Group("Nine", "Equal", "9")));
        object Row(int buyer, int line) => new Dictionary<string, object?> { ["Buyers.BuyerId"] = buyer, ["Lines.BuyerId"] = line, ["Lines.Amount"] = 5m, ["Buyers.Code"] = "Code" };
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["rows"] = new[] { Row(42, 7), Row(42, 8), Row(42, 9) } });
        var lines = await Lines(ordinary, rows);
        Assert.Equal(9, lines.Length);
        string[] expected = ["Nine", .. lines[7..], .. lines[..6]];
        Assert.Equal(expected, await Lines(report, rows));
    }

    [Fact]
    public async Task ASubreportDecidesItsOrderWithItsOwnParameterValue()
    {
        static byte[] WithSort(byte[] report) =>
            ReportDocument.Open(report).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Sort", Type = "Number" }));
        var parent = ReportDocument.Open(WithSort(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Integer)])));
        int header = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header");
        var child = SetOrder(WithSort(Report()), "Formula", new() { Formula = "{?Sort}" });
        var report = parent.InsertControl(new("", header, "Subreport", "Sub", new(0, 0, 9000, 300)) { Report = child, ReportName = "Sub.rpt" });
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["rows"] = Array.Empty<object>(), ["parameters"] = new { Sort = 0 },
            ["subreports"] = new Dictionary<string, object?> { ["Sub.rpt"] = Rows(Records.Where(r => r.Region != null)).GetProperty("rows") },
            ["subreportParameters"] = new Dictionary<string, object?> { ["Sub.rpt"] = new { Sort = 1 } }
        });
        Assert.Equal("West South North East Center", string.Join(" ", (await Lines(report, rows)).Where(l => char.IsLetter(l[0]))));
    }

    // The report links its own parameter Limit, or the field of its one record, to the parameter of the subreport.
    private static byte[] Linked(byte[] child, string source)
    {
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Integer)]));
        if (source == "?Limit") parent = ReportDocument.Open(parent.SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Limit", Type = "Number" })));
        int footer = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        parent = ReportDocument.Open(parent.InsertControl(new("", footer, "Subreport", "Sub", new(0, 0, 9000, 300)) { Report = child, ReportName = "Sub.rpt" }));
        return parent.SetSubreportLink(new(parent.Layout.Sections[footer].Objects.Single(o => o.Name == "Sub").Id, "Key", source, "Add"));
    }

    private static JsonElement LinkedRows(double limit, bool parameter = false) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
    {
        ["rows"] = new[] { new Dictionary<string, object?> { ["ledger.id"] = limit } }, ["parameters"] = parameter ? new { Limit = limit } : new { },
        ["subreports"] = new Dictionary<string, object?> { ["Sub.rpt"] = Rows(Records.Where(r => r.Region != null)).GetProperty("rows") }
    });

    private static byte[] WithKey(byte[] report) =>
        ReportDocument.Open(report).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));

    // Regions A, B, A, A and C in the order of the records. The two groups on A have each their own summary.
    [Theory]
    [InlineData("Count({ledger.id}, {ledger.region}) > 1", "A 3.00 4.00 70.00")]
    [InlineData("Count({ledger.id}, {ledger.region}) = 1", "A 1.00 10.00 B 2.00 20.00 C 5.00 5.00")]
    [InlineData("Sum({ledger.amount}, {ledger.region}) > 25", "A 3.00 4.00 70.00")]
    // The two stay apart without the group between them.
    [InlineData("Sum({ledger.amount}, {ledger.region}) in [10, 70]", "A 1.00 10.00 A 3.00 4.00 70.00")]
    [InlineData("GroupNumber <> 2", "A 1.00 10.00 A 3.00 4.00 70.00 C 5.00 5.00")]
    public async Task AGroupSelectionCountsEachGroupInOriginalOrderByItself(string selection, string expected)
    {
        (string?, int, decimal)[] records = [("A", 1, 10m), ("B", 2, 20m), ("A", 3, 30m), ("A", 4, 40m), ("C", 5, 5m)];
        byte[] stored = Direct(Report(), 0, 2), formula = Direct(OnFormula("If {ledger.region} = 'A' Then 1 Else If {ledger.region} = 'B' Then 2 Else 3"), 0, 2);
        Assert.Equal("A 1.00 10.00 B 2.00 20.00 A 3.00 4.00 70.00 C 5.00 5.00", string.Join(" ", await Lines(stored, Rows(records))));
        Assert.Equal(expected, string.Join(" ", await Lines(Select(stored, selection), Rows(records))));
        Assert.Equal(expected, string.Join(" ", await Lines(Select(SetOrder(Report(), "Formula", new() { Formula = "crOriginalOrder" }), selection), Rows(records))));
        Assert.Equal(expected.Replace('A', '1').Replace('B', '2').Replace('C', '3'), string.Join(" ", await Lines(Select(formula, selection.Replace("{ledger.region}", "{@Band}")), Rows(records))));
        // A linked subreport counts the records of its link: here all but the last.
        var doc = ReportDocument.Open(WithKey(Select(stored, selection)));
        var record = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        byte[] child = doc.SetScript(new("", record.Name, "Crystal", "Boolean", "{ledger.id} < {?Key}") { Ordinal = record.Ordinal, Kind = record.Kind });
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["rows"] = new[] { new Dictionary<string, object?> { ["ledger.id"] = 5 } }, ["subreports"] = new Dictionary<string, object?> { ["Sub.rpt"] = Rows(records).GetProperty("rows") }
        });
        Assert.Equal(expected.Replace(" C 5.00 5.00", ""), string.Join(" ", await Lines(Linked(child, "ledger.id"), rows)));
    }

    // RptStudio inserts a group only on some of the formulas that Crystal takes, so the group comes before its formula.
    private static byte[] OnFormula(string formula)
    {
        byte[] report = ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Decimal)]);
        report = Place(Script(report, "Band", "{ledger.amount}"), "Details", "@Band", "Formula");
        var doc = ReportDocument.Open(ReportDocument.Open(report).InsertGroup(new("", "@Band", "Ascending", "ledger.amount")));
        var details = doc.Layout.Sections.Single(s => s.Name == "Details");
        report = doc.DeleteControl(Assert.Single(details.Objects).Id);
        return Script(Place(report, "Details", "ledger.id", null), "Band", formula);
    }

    // The records of a linked subreport get the value of such a formula when the link is known.
    [Theory]
    [InlineData("If {ledger.amount} > 35 Then 2 Else 1", "60.00 160.00")]
    [InlineData("If {ledger.amount} > {?Key} Then 2 Else 1", "150.00 70.00")]
    [InlineData("If {ledger.amount} > {?Key} Then 'low' Else 'high'", "150.00 70.00")]
    [InlineData("If {ledger.amount} > {?Key} Then CDate(2026, 1, 2) Else CDate(2026, 1, 1)", "150.00 70.00")]
    public async Task ALinkedSubreportGroupsOnAFormulaCalculatedWhileTheRecordsAreRead(string formula, string expected)
    {
        byte[] report = WithKey(OnFormula("{ledger.amount}"));
        foreach (string time in new[] { "", "WhileReadingRecords; " })
        {
            var lines = await Lines(Linked(Script(report, "Band", time + formula), "ledger.id"), LinkedRows(65));
            Assert.Equal(expected, string.Join(" ", lines.Where(l => l.EndsWith("0.00"))));
        }
    }

    // The runs are numbered over the records that the link selects.
    [Theory]
    [InlineData("crOriginalOrder", "ledger.id")]
    [InlineData("{?Key}", "?Limit")]
    public async Task ALinkedSubreportKeepsTheOriginalOrderOfTheRecordsItSelects(string formula, string source)
    {
        var child = SetOrder(WithKey(Report()), "Formula", new() { Formula = formula });
        var doc = ReportDocument.Open(child);
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        child = doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "{ledger.amount} > {?Key}") { Ordinal = selection.Ordinal, Kind = selection.Kind });
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["rows"] = new[] { new Dictionary<string, object?> { ["ledger.id"] = 2 } }, ["parameters"] = source == "?Limit" ? new { Limit = 2 } : new { },
            ["subreports"] = new Dictionary<string, object?> { ["Sub.rpt"] = Rows([("Z", 1, 10m), ("Z", 2, 20m), ("A", 3, 30m), ("A", 4, 1m), ("Z", 5, 40m)]).GetProperty("rows") }
        });
        Assert.Equal(["Z", "1.00", "2.00", "30.00", "A", "3.00", "30.00", "Z", "5.00", "40.00"], await Lines(Linked(child, source), rows));
    }

    [Fact]
    public async Task OriginalOrderBesideNamedGroupsPrintsAscending()
    {
        var doc = ReportDocument.Open(Report());
        var report = SetOrder(doc.InsertGroup(new("", "ledger.id", "Ascending", "ledger.amount")), "Specified", Named("Separate", Group("North", "Equal", "South")));
        // The named group North has the region South. The region North has one record between its two.
        var rows = Rows([("South", 5, 10m), ("North", 7, 20m), ("South", 5, 30m)]);
        string[] expected = ["North", "5", "5.00", "5.00", "40.00", "40.00", "North", "7", "7.00", "20.00", "20.00"];
        Assert.Equal(expected, await Lines(report, rows));
        Assert.Equal(expected, await Lines(SetOrder(report, "Formula", new() { Formula = "crOriginalOrder" }, 1), rows,
            "Group 2 ({ledger.id}) prints in ascending order: RptStudio cannot print the original order in a report with named groups."));
    }

    // The table has a column with the name of the group's formula, as the rows of a database have.
    [Fact]
    public async Task AFormulaWithTheNameOfAColumnKeepsItsOwnValues()
    {
        var doc = ReportDocument.Open(Script(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Integer), new("amount", TableColumnType.Decimal)]), "amount", "{ledger.amount}"));
        var report = Script(doc.InsertGroup(new("", "@amount", "Ascending", "ledger.amount")), "amount", "If {ledger.amount} > 100 Then 1 Else 2");
        report = SetOrder(report, "Specified", Named("Separate", Group("High", "Equal", "1")));
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { new { id = 1, amount = 5m }, new { id = 2, amount = 7m }, new { id = 3, amount = 150m } } });
        Assert.Equal(["High", "150.00", "2", "12.00"], await Lines(report, rows));
    }

    [Fact]
    public async Task AnOrderFormulaReadsAMainParameterThroughItsLink()
    {
        var child = SetOrder(WithKey(Report()), "Formula", new() { Formula = "{?Key}" });
        Assert.Equal("West South North East Center", string.Join(" ", (await Lines(Linked(child, "?Limit"), LinkedRows(1, parameter: true))).Where(l => char.IsLetter(l[0]))));
        Assert.Equal("Center East North South West", string.Join(" ", (await Lines(Linked(child, "ledger.id"), LinkedRows(1),
            "Group 1 ({ledger.region}) prints in its stored order, ascending: its order formula reads {?Key}, which the main report sets for each record.")).Where(l => char.IsLetter(l[0]))));
    }

    // The names are computed before the subreport gets its values, so the group keeps its own values and says why.
    [Theory]
    [InlineData("If {ledger.amount} > {?Key} Then 2 Else 1")]
    [InlineData("WhileReadingRecords; If {ledger.amount} > 35 Then 2 Else 1")]
    public async Task NamedGroupsThatNeedAValueOfTheMainReportPrintInAscendingOrder(string band)
    {
        var child = ReportDocument.Open(WithKey(ReportDocument.CreateFromTable("ledger",
            [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Decimal)])));
        child = ReportDocument.Open(child.SetScript(new("", "Band", "Crystal", "Auto", "{ledger.amount}")));
        var ordinary = child.InsertGroup(new("", "@Band", "Ascending", "ledger.amount"));
        var named = Script(SetOrder(ordinary, "Specified", Named("Together", Group("Big", "Equal", "2"), Group("Small", "Equal", "1"))), "Band", band);
        ordinary = Script(ordinary, "Band", band);
        var expected = await Lines(Linked(ordinary, "ledger.id"), LinkedRows(35));
        Assert.NotEmpty(expected);
        Assert.Equal(expected, await Lines(Linked(named, "ledger.id"), LinkedRows(35),
            "Group 1 ({@Band}) prints in ascending order: its named groups need a value that the main report gives the subreport."));
    }

    [Theory]
    [InlineData("Time", "08:30:00", "{?When} = Time (8, 30, 0)")]
    [InlineData("Date", "2026-02-05", "{?When} = Date (2026, 2, 5)")]
    [InlineData("Currency", "12.5", "ToText({?When}) = ToText($12.50)")]
    public async Task AnOrderFormulaReadsAParameterInItsOwnType(string type, string value, string condition)
    {
        var report = ReportDocument.Open(Report()).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "When", Type = type }));
        report = SetOrder(report, "Formula", new() { Formula = $"If {condition} Then crDescendingOrder Else crAscendingOrder" });
        object supplied = type == "Currency" ? decimal.Parse(value, CultureInfo.InvariantCulture) : value;
        var rows = Rows(Records.Where(r => r.Region != null), new Dictionary<string, object> { ["When"] = supplied });
        Assert.Equal("West South North East Center", string.Join(" ", (await Lines(report, rows)).Where(l => char.IsLetter(l[0]))));
    }

    // The order formula gets each kind of parameter value as a formula on the page gets it.
    [Theory]
    [InlineData("Number", "Discrete", "\"1\"", "{?P} = 1")]
    [InlineData("Number", "Discrete", "1", "{?P} = 1")]
    [InlineData("Boolean", "Discrete", "\"true\"", "{?P}")]
    [InlineData("Boolean", "Discrete", "1", "{?P}")]
    [InlineData("String", "Discrete", "\"1\"", "{?P} + '2' = '12'")]
    [InlineData("String", "Discrete", "1", "{?P} + '2' = '12'")]
    [InlineData("Time", "Discrete", "\"08:30:00\"", "{?P} = Time (8, 30, 0)")]
    [InlineData("DateTime", "Discrete", "\"2026-02-05T08:30:00\"", "{?P} = DateTime (2026, 2, 5, 8, 30, 0)")]
    [InlineData("DateTime", "Discrete", "\"2026-02-05T08:30:00.000Z\"", "{?P} = DateTime (2026, 2, 5, 8, 30, 0)")]
    [InlineData("Currency", "Discrete", "\"12.5\"", "{?P} > 12")]
    [InlineData("Currency", "Range", "{\"lower\":12.5}", "ToText(Minimum({?P})) = ToText($12.50)")]
    [InlineData("Date", "Range", "{\"lower\":\"2026-02-05\"}", "Date (2026, 2, 6) In {?P}")]
    public async Task AnOrderFormulaReadsAParameterAsAPrintedFormulaDoes(string type, string kind, string value, string condition)
    {
        var report = ReportDocument.Open(Report()).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "P", Type = type, ValueKind = kind }));
        report = Place(Script(report, "Shown", $"If {condition} Then 'yes' Else 'no'"), "Group footer", "@Shown", "Formula");
        report = SetOrder(report, "Formula", new() { Formula = $"If {condition} Then crDescendingOrder Else crAscendingOrder" });
        var lines = await Lines(report, Rows(Records.Where(r => r.Region != null), new Dictionary<string, object> { ["P"] = JsonSerializer.Deserialize<JsonElement>(value) }));
        Assert.Equal(5, lines.Count(l => l.EndsWith("yes", StringComparison.Ordinal)));
        Assert.Equal("West South North East Center", string.Join(" ", lines.Where(l => char.IsLetter(l[0]) && l != "yes")));
    }

    // "Convert database NULL values to default" is the fifth byte of the report options.
    internal static byte[] ConvertNulls(byte[] report)
    {
        var payload = ParameterAuthoringTests.Payload(report);
        payload[TslvReader.ReadAll(payload).First(r => r.Tag == 352).StreamOffset + 12] = 96 ^ 1;
        return NativeReportFixture.ReplaceContents(report, "", envelope => ContentsCodec.Encode(payload, envelope));
    }

    [Fact]
    public async Task ANullThatTheReportConvertsStaysZeroInItsGroup()
    {
        var report = ConvertNulls(Select(SetOrder(Report("ledger.amount"), "Specified", Named("Separate", Group("Ten", "Equal", "10"))), "Count({ledger.id}, {ledger.amount}) > 1"));
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object>
            { ["rows"] = new[] { Row(1, null), Row(2, 0m), Row(3, 5m) } });
        Assert.Equal(["1.00", "2.00", "0.00"], (await Lines(report, rows))[1..]);
        var plain = await Lines(ConvertNulls(Select(Report("ledger.amount"), "Count({ledger.id}, {ledger.amount}) > 1")), rows);
        Assert.Equal(["1.00", "2.00", "0.00"], plain[1..]);
        // In original order the two are one run.
        var original = await Lines(ConvertNulls(Select(Direct(Report("ledger.amount"), 0, 2), "Count({ledger.id}, {ledger.amount}) > 1")), rows);
        Assert.Equal(["1.00", "2.00", "0.00"], original[1..]);
        static object Row(int id, decimal? amount) => new Dictionary<string, object?> { ["ledger.id"] = id, ["ledger.region"] = "South", ["ledger.amount"] = amount };
    }

    // The total of the report counts the records that the specified order discards, whatever else the selection reads.
    [Theory]
    [InlineData("")]
    [InlineData(" And GroupName({ledger.region}) <> 'x'")]
    public async Task AReportTotalInAGroupSelectionCountsTheDiscardedRecords(string also)
    {
        byte[] report = SetOrder(Report(), "Specified", Named("Separate", Group("North", "Equal", "North"), Group("South", "Equal", "South")));
        report = Select(GroupOrderAuthoringTests.WithOthers(report, 1), "Sum({ledger.amount}, {ledger.region}) > Sum({ledger.amount}) * 0.4" + also);
        // North is 45 percent of the report, and South is less.
        Assert.Equal("North 1.00 50.00", string.Join(" ", await Lines(report, Rows([("North", 1, 50m), ("South", 2, 35m), ("West", 3, 25m)]))));
    }

    [Fact]
    public async Task AReportTotalInAGroupSelectionIsExact()
    {
        var lines = await Lines(Select(Report(), "Sum({ledger.amount}) > 0"), Rows([("North", 1, 9007199254740993m), ("South", 2, -9007199254740992m)]));
        Assert.Equal(["North", "South"], lines.Where(l => char.IsLetter(l[0])));
    }

    // The group outside a specified order counts them too, and a formula is not asked for a record that no summary counts.
    [Fact]
    public async Task AnOuterTotalInAGroupSelectionCountsTheDiscardedRecords()
    {
        byte[] report = ReportDocument.Open(Report()).InsertGroup(new("", "ledger.id", "Ascending", "ledger.amount"));
        report = SetOrder(report, "Specified", Named("Separate", Group("One", "Equal", "1"), Group("Two", "Equal", "2")), 1);
        report = Select(GroupOrderAuthoringTests.WithOthers(report, 1), "Sum({ledger.amount}, {ledger.id}) > Sum({ledger.amount}, {ledger.region}) * 0.4 And GroupName({ledger.id}) <> 'x'");
        string text = string.Join(" ", await Lines(report, Rows([("North", 1, 50m), ("North", 2, 35m), ("North", 3, 25m)])));
        Assert.Contains("One", text);
        Assert.DoesNotContain("Two", text);
    }

    [Fact]
    public async Task ASelectionDoesNotReadAFormulaOnARecordThatItsSummaryLeavesOut()
    {
        byte[] report = SetOrder(Report(), "Specified", Named("Separate", Group("One", "Equal", "1"), Group("Two", "Equal", "2")));
        report = Script(GroupOrderAuthoringTests.WithOthers(report, 1), "Number", "ToNumber({ledger.region})");
        report = Select(report, "GroupName({ledger.region}) <> 'x' And Sum({@Number}, {ledger.region}) > 1 And Count({ledger.id}) = 3");
        Assert.Equal("Two 2.00 20.00", string.Join(" ", await Lines(report, Rows([("1", 1, 10m), ("2", 2, 20m), ("Other", 3, 30m)]))));
    }

    [Theory]
    [InlineData("Sum({@Copy}) = Sum({ledger.amount})", false, 0.10, 0.20)]
    [InlineData("Sum({ledger.amount}) = 0.3 And Average({ledger.amount}) = 0.1", true, 0.10, 0.20, null)]
    [InlineData("Average({ledger.amount}) <= 0.70", false, 0.70, 0.70, 0.70)]
    [InlineData("Average({ledger.amount}) = 7.89 And Average({@Copy}) = 7.89", false, 7.89, 7.89, 7.89)]
    [InlineData("Average({ledger.amount}) = 10 / 3", false, 3.0, 3.0, 4.0)]
    [InlineData("Sum({@Third}) = 1", false, 1.0, 1.0, 1.0)]
    [InlineData("Sum({@Third}) = 0", false, -1.0, -1.0, -1.0, 3.0)]
    [InlineData("Sum({@Third}) = 0.01", false, 1.0, -1.0, 30.0, 0.03, -30.0)]
    [InlineData("Sum({@Tenth}) = 1 And {@Tenth} <> 0.3", false, 3.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0)]
    [InlineData("Sum({@Copy}) = 1 And Sum({ledger.amount}) = 1", false, 1 / 3.0, 1 / 3.0, 1 / 3.0)]
    [InlineData("Sum({ledger.amount}, {ledger.region}) = {@Copy}", false, 1 / 3.0, 3 * 0.1)]
    [InlineData("Maximum({@Third}, {ledger.region}) = {ledger.amount} / 3", false, 0.10, 0.20, 1.0)]
    public async Task ASelectionCountsAmountsExactly(string selection, bool nulls, params double?[] amounts)
    {
        byte[] report = Select(Script(Script(Script(Report(), "Copy", "{ledger.amount}"), "Third", "{ledger.amount} / 3"), "Tenth", "{ledger.amount} * 0.1"), selection);
        var rows = JsonSerializer.SerializeToElement(new { rows = amounts.Select((amount, i) => new Dictionary<string, object?>
            { ["ledger.id"] = i + 1, ["ledger.region"] = "R" + i, ["ledger.amount"] = amount }) });
        Assert.Equal(amounts.Length, (await Lines(nulls ? ConvertNulls(report) : report, rows)).Count(l => l[0] == 'R'));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Average({ledger.amount}, {ledger.amount}) = 0")]
    [InlineData("{ledger.amount} = 0")]
    public async Task AGroupOfConvertedNullsInOriginalOrderPrintsAsInAscendingOrder(string selection)
    {
        byte[] report = ConvertNulls(selection == "" ? Report("ledger.amount") : Select(Report("ledger.amount"), selection));
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { 1, 2 }.Select(id => new Dictionary<string, object?> { ["ledger.id"] = id, ["ledger.region"] = "South", ["ledger.amount"] = null }) });
        string[] ascending = await Lines(report, rows);
        Assert.Equal(["1.00", "2.00", "0.00"], ascending[1..]);
        Assert.Equal(ascending, await Lines(Direct(report, 0, 2), rows));
    }

    [Theory]
    [InlineData("")]
    [InlineData("WhileReadingRecords; ")]
    public async Task ATimeFormulaComparesWithItsMaximum(string time)
    {
        byte[] report = Select(Script(Report(), "Clock", time + "CTime({ledger.id}, 0, 0)", "Time"), "{@Clock} = Maximum({@Clock}, {ledger.region}) And {@Clock} > CTime(1, 0, 0)");
        Assert.Equal("South 2.00 20.00", string.Join(" ", await Lines(report, Rows([("North", 1, 10m), ("South", 2, 20m)]))));
    }

    // The group footer prints the same value as the selection compares.
    [Theory]
    [InlineData("Average", "ledger.amount", "5", "5.00")]
    [InlineData("Minimum", "ledger.amount", "0", "0.00")]
    [InlineData("Count", "ledger.amount", "2", "2.00")]
    [InlineData("DistinctCount", "ledger.amount", "2", "2.00")]
    [InlineData("Minimum", "ledger.region", "\"\"", "")]
    [InlineData("Maximum", "ledger.region", "\"a\"", "a")]
    public async Task AGroupSelectionReadsANullThatTheReportConvertsAsItPrints(string function, string field, string value, string printed)
    {
        byte[] report = ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Decimal)]);
        report = ReportDocument.Open(report).InsertGroup(new("", "ledger.id", "Ascending", "ledger.amount"));
        report = Select(ReportDocument.Open(report).InsertGroupSummary(new(":g0", field, function)), $"{function}({{{field}}}, {{ledger.id}}) = {value}");
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["rows"] = new[] { Row(1, 10m, "a"), Row(1, null, null), Row(2, 20m, "c"), Row(2, 20m, "b"), Row(2, 20m, "b") } });
        Assert.Equal($"1 10.00 {printed}".Trim(), string.Join(" ", await Lines(ConvertNulls(report), rows)));
        static object Row(int id, decimal? amount, string? region) => new Dictionary<string, object?> { ["ledger.id"] = id, ["ledger.region"] = region, ["ledger.amount"] = amount };
    }

    // A report on customer.customer_id and customer.since_date with a group for each interval of the date.
    private static byte[] DateGroup(string interval, string order)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalStamps.rpt")));
        return doc.InsertGroup(new("", "customer.since_date", order) { Interval = interval });
    }

    private static JsonElement DateRows(params string[] days) => JsonSerializer.SerializeToElement(new Dictionary<string, object>
        { ["rows"] = days.Select((day, i) => new Dictionary<string, object?> { ["customer.customer_id"] = i + 1, ["customer.since_date"] = day }) });

    [Fact]
    public async Task AnIntervalWithoutAnOriginalOrderSaysSo()
    {
        var descending = DateGroup("Monthly", "Descending");
        var rows = DateRows("2026-02-05T00:00:00", "2026-01-05T00:00:00", "2026-03-05T00:00:00");
        var expected = await Lines(SetOrder(descending, "Ascending"), rows);
        Assert.NotEqual(expected, await Lines(descending, rows));
        Assert.Equal(expected, await Lines(SetOrder(descending, "Formula", new() { Formula = "crOriginalOrder" }), rows,
            "Group 1 ({customer.since_date}) prints in ascending order: its order formula returns crOriginalOrder, which RptStudio cannot print for this group."));

        // One group on an interval keeps every group of the report from the order of the records.
        var both = ReportDocument.Open(DateGroup("Monthly", "Ascending")).InsertGroup(new("", "customer.customer_id", "Descending"));
        Assert.Equal(await Lines(SetOrder(both, "Ascending", level: 1), rows), await Lines(SetOrder(both, "Formula", new() { Formula = "crOriginalOrder" }, 1), rows,
            "Group 2 ({customer.customer_id}) prints in ascending order: its order formula returns crOriginalOrder, which RptStudio cannot print for this group."));
    }

    // RptStudio does not write named groups for a date. A stored report can have them.
    [Theory]
    [InlineData("Together")]
    [InlineData("Separate")]
    public async Task NamedGroupsOfADatePrintTheirNames(string others)
    {
        var ordinary = DateGroup("Monthly", "Ascending");
        var report = ordinary;
        const string condition = "{customer.since_date} < DateTime (2026, 02, 01, 00, 00, 00)";
        var payload = ParameterAuthoringTests.Payload(report);
        var records = TslvReader.ReadAll(payload);
        int at = records.FindIndex(r => r.Tag == 229);
        var stored = NativeGroupCondition.Read(records[at], 0)!;
        payload = NativeFieldPool.Splice(payload, [(records[at].StreamOffset, records[at + 1].StreamOffset,
            [..stored.Write(3, others == "Together" ? "The rest" : null, true, null), ..NativeGroupCondition.WriteNamed(others, [("Early", condition)])])]);
        report = NativeReportFixture.ReplaceContents(report, "", envelope => ContentsCodec.Encode(payload, envelope));
        Assert.Equal("Specified", Assert.Single(ReportDocument.Open(report).Layout.Groups).Order);

        var lines = await Lines(report, DateRows("2026-02-05T00:00:00", "2026-01-05T00:00:00", "2026-03-05T00:00:00", "2026-02-08T00:00:00"));
        string[] months = [Month(2), Month(3)], names = ["Early", "The rest", .. months];
        string[] expected = others == "Together" ? ["Early", "The rest"] : ["Early", .. months];
        Assert.Equal(expected, lines.Where(names.Contains));
        // Each month prints and is selected as in an ordinary group.
        var february = DateRows("2026-02-05T00:00:00", "2026-02-08T00:00:00", "2026-03-05T00:00:00");
        string selection = $"GroupName({{customer.since_date}}, \"monthly\") = \"{new DateTime(2026, 2, 1).ToString("MMMM - yyyy", CultureInfo.CurrentCulture)}\"";
        lines = await Lines(Select(ordinary, selection), february);
        Assert.Equal([Month(2)], lines.Where(names.Contains));
        if (others == "Separate") Assert.Equal(lines, await Lines(Select(report, selection), february));
        static string Month(int month) => new DateTime(2026, month, 1).ToString(PrintGroupNames.MonthlyPattern, CultureInfo.InvariantCulture);
    }

    // The first formula of the report is what the parsed model would read after such a name.
    [Fact]
    public async Task ANameWithTheWordsOfTheOrderFormulaKeepsTheNamedGroups()
    {
        var report = ReportDocument.CreateFromTable("ledger",
            [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Decimal)]);
        report = ReportDocument.Open(Script(report, "Down", "crDescendingOrder")).InsertGroup(new("", "ledger.region", "Ascending"));
        const string others = "Not @Group Sort Order Formula";
        Assert.Equal(["Near", "North", others], await Lines(SetOrder(report, "Specified", Regions with { OthersName = others })));
    }

    [Fact]
    public async Task TheFormulaOfTheGroupStillPrintsWhereItIsPlaced()
    {
        var report = SetOrder(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TransitTime.rpt")), "Specified",
            Named("Together", Group("Slow", "GreaterOrEqual", "5"), Group("Quick", "Between", "0", "2")));
        static object Row(int id, string delivery) => new Dictionary<string, object?>
        {
            ["shipment.shipment_id"] = id, ["shipment.actual_pickup"] = "2025-10-01T06:00:00", ["shipment.actual_delivery"] = delivery,
            ["shipment.weight_kg"] = 1m, ["shipment.freight_cost"] = 1m, ["shipment.volume_m3"] = 1m
        };
        var lines = await Lines(report, JsonSerializer.SerializeToElement(new Dictionary<string, object>
            { ["rows"] = new[] { Row(1, "2025-10-03T12:00:00"), Row(2, "2025-10-06T06:00:00") } }));
        Assert.Equal(["Transit days: 5.00", "Transit days: 2.00"], lines.Where(l => l.StartsWith("Transit days:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AMissingGroupColumnIsNamedAsForAnOrdinaryGroup()
    {
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["rows"] = new[] { new Dictionary<string, object> { ["ledger.id"] = 1, ["ledger.amount"] = 1m } } });
        var warnings = (await PrintedReport.RenderAsync(Report(), rows)).Warnings;
        Assert.Contains("region", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Equal(warnings, (await PrintedReport.RenderAsync(SetOrder(Report(), "Specified", Regions), rows)).Warnings);
    }

    // GroupName in a formula field that the group selection reads.
    [Fact]
    public async Task AGroupSelectionReadsTheNameOfANamedGroup()
    {
        var report = SetOrder(Script(Report(), "Label", "GroupName({ledger.region})"), "Specified", Regions);
        report = Select(report, "{@Label} = \"Near\"");
        Assert.Equal(["Near", "1.00", "3.00", "40.00"], await Lines(report));
    }

    // Two columns that would print under one name. The named groups, the summary and the placed fields each read their own.
    [Theory]
    [InlineData("area code", "area_code")]
    [InlineData("area_code", "area code")]
    public async Task NamedGroupsReadTheirOwnOneOfTwoColumnsWithNearlyTheSameName(string field, string other)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("ledger",
            [new("area code", TableColumnType.Integer), new("area_code", TableColumnType.Integer), new("amount", TableColumnType.Integer)]));
        var report = Place(Place(doc.InsertGroup(new("", "ledger." + field, "Ascending", "ledger.amount")), "Details", "ledger." + field, null, 4000), "Details", "ledger." + other, null);
        report = Script(report, "Sum of it", $"Sum({{ledger.amount}}, {{ledger.{field}}})");
        report = Select(SetOrder(report, "Specified", Named("Separate", Group("Two and three", "Between", "2", "3"))), $"Sum({{ledger.amount}}, {{ledger.{field}}}) > 5");
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { (1, 30, 10), (2, 20, 20), (3, 10, 40), (4, 5, 5) }.Select(r =>
            new Dictionary<string, object> { ["ledger." + field] = r.Item1, ["ledger." + other] = r.Item2, ["ledger.amount"] = r.Item3 }) });
        Assert.Equal(["Two and three", "2.00 20.00", "3.00 10.00", "60.00", "1", "1.00 30.00", "10.00"], await Lines(report, rows));
    }

    [Fact]
    public async Task APercentageOfTheReportTakesAllRecordsOfANamedGroup()
    {
        var report = ReportDocument.Open(SetOrder(Report(), "Specified", Regions)).InsertGroupSummary(new(":g0", "ledger.amount", "Sum", PercentageOf: NewGroupSummary.Report));
        Assert.Equal(["14.29%", "25.00%", "60.71%"], (await Lines(report)).Where(line => line.Contains('%')));
    }

    // The keys of a selection on a group that a formula makes come from the printed groups, the named ones above it too.
    [Fact]
    public async Task ASelectionOnAFormulaGroupKeepsTheNamedGroupsAboveItApart()
    {
        var doc = ReportDocument.Open(Script(Report(), "Odd", "{ledger.id} Mod 2"));
        var report = SetOrder(doc.InsertGroup(new("", "@Odd", "Ascending", "ledger.amount")), "Specified", Regions);
        Assert.Equal(["Near", "1.0", "1.00", "3.00", "40.00", "40.00", "The rest", "0.0", "4.00", "6.00", "100.00", "100.00"],
            // The name of the group has the decimal sign of the computer's language.
            (await Lines(Select(report, "Count({ledger.id}, {@Odd}) = 2"))).Select(line => line.Replace(',', '.')));
    }

    // A number has a column of its own for the groups that are not named, which is empty in the records of a named group.
    [Fact]
    public async Task ABoxFollowsTheNamedGroupsOfANumberToTheirFooters()
    {
        var doc = ReportDocument.Open(Report("ledger.id"));
        int header = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group header", StringComparison.OrdinalIgnoreCase));
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group footer", StringComparison.OrdinalIgnoreCase));
        doc = ReportDocument.Open(doc.InsertControl(new("", header, "Box", "Frame", new(8000, 20, 1000, 200))));
        var report = doc.SetDrawingDestination(new(doc.Layout.Sections[header].Objects.Single(o => o.Name == "Frame").Id, footer, 200));
        var rows = Rows(Records);
        var ordinary = await Boxes(report);
        Assert.NotEmpty(ordinary);
        Assert.Equal(ordinary, await Boxes(SetOrder(report, "Specified", Named("Separate", Group("1", "Equal", "1"), Group("2", "Equal", "2")))));

        async Task<string[]> Boxes(byte[] file)
        {
            using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(file, rows)).Pdf);
            return pdf.GetPages().SelectMany(p => p.Paths.Select(d => d.GetBoundingRectangle()).OfType<UglyToad.PdfPig.Core.PdfRectangle>())
                .Where(r => r.Height > 20 && r.Height < 100).Select(r => FormattableString.Invariant($"{r.Left:0.0} {r.Bottom:0.0} {r.Width:0.0} {r.Height:0.0}")).ToArray();
        }
    }

    [Fact]
    public async Task ABlankIntervalNamesTheGroup()
    {
        var report = ReportDocument.Open(Report()).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Manager's limit", Type = "Number" }));
        report = Script(report, "Label", "If Sum ({ledger.amount}) > {?Manager's limit} Then GroupName ({ledger.region}, ' ') Else ''");
        report = SetOrder(Place(report, "Group footer", "@Label", "Formula"), "Specified", Regions);
        var rows = Rows(Records, new Dictionary<string, object> { ["Manager's limit"] = 0 });
        Assert.Equal(3, (await Lines(report, rows)).Count(l => l.EndsWith(" Near", StringComparison.Ordinal) || l.EndsWith(" North", StringComparison.Ordinal) || l.EndsWith(" The rest", StringComparison.Ordinal)));
        Assert.Equal("Near", (await Lines(Select(report, "GroupName ({ledger.region}, \"\t\") = \"Near\""), rows))[0]);
    }

    // The name of a number that keeps its own group is the same as in an ordinary group, printed and in a selection.
    [Theory]
    [InlineData("GroupName({ledger.id})")]
    [InlineData("'No ' + GroupName({ledger.id})")]
    public async Task ANumberThatKeepsItsOwnGroupHasTheNameOfAnOrdinaryGroup(string text)
    {
        var ordinary = Place(Script(Report("ledger.id"), "Label", text), "Group footer", "@Label", "Formula");
        var named = SetOrder(ordinary, "Specified", Named("Separate", Group("One", "Equal", "1")));
        var rows = Rows([("South", 1234, 1m), ("South", 5, 2m)]);
        Assert.Equal(await Lines(ordinary, rows), await Lines(named, rows));
        foreach (string name in new[] { "1234", "1,234", "1,234.00", "1 234,00" })
            Assert.Equal(await Lines(Select(ordinary, $"GroupName({{ledger.id}}) = \"{name}\""), rows), await Lines(Select(named, $"GroupName({{ledger.id}}) = \"{name}\""), rows));
    }

    // The second field of these summaries is a value, and a third one names the group.
    [Theory]
    [InlineData("NthLargest(2, {ledger.id})")]
    [InlineData("NthSmallest(2, {ledger.id})")]
    [InlineData("PthPercentile(50, {ledger.id})")]
    [InlineData("WeightedAverage({ledger.amount}, {ledger.id})")]
    [InlineData("Correlation({ledger.amount}, {ledger.id})")]
    [InlineData("Covariance({ledger.amount}, {ledger.id})")]
    public async Task ASummaryOfTheGroupsOwnFieldIsNotForTheGroup(string text)
    {
        var ordinary = Place(Script(Report("ledger.id"), "Total", text, "Number"), "Report footer", "@Total", "Formula");
        var named = SetOrder(ordinary, "Specified", Named("Together", Group("Low", "Less", "4")));
        Assert.Equal((await Lines(ordinary))[^1], (await Lines(named))[^1]);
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
    [InlineData("1 / {?Sort}", "cannot be evaluated: Division by zero.")]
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
