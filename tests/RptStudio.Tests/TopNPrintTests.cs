using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Tests;

/// <summary>The groups that a top or bottom N prints. RptStudio cannot write one, so the tests store it as Crystal does: the
/// N in the group's condition, and a sort with the slot of the summary that ranks the groups.</summary>
public sealed class TopNPrintTests
{
    private const string Amount = "ledger.amount";

    private static readonly (string? Region, int Id, decimal Amount)[] Regions = [.. GroupOrderPrintTests.Records.Where(r => r.Region != null)];

    private static JsonElement Rows(IEnumerable<(string? Region, int Id, decimal Amount)>? records = null) => GroupOrderPrintTests.Rows(records ?? Regions);

    private static byte[] Table() => ReportDocument.CreateFromTable("ledger",
        [new("id", TableColumnType.Integer), new("region", TableColumnType.Text), new("amount", TableColumnType.Decimal)]);

    private static byte[] Script(byte[] report, string name, string text)
    {
        var doc = ReportDocument.Open(report);
        return doc.SetScript(new("", name, "Crystal", "Auto", text) { Ordinal = doc.Layout.Scripts.SingleOrDefault(s => s.Name == name)?.Ordinal });
    }

    private static byte[] Select(byte[] report, string kind, string text)
    {
        var doc = ReportDocument.Open(report);
        var selection = doc.Layout.Scripts.Single(s => s.Kind == kind);
        return doc.SetScript(new("", selection.Name, "Crystal", "Boolean", text) { Ordinal = selection.Ordinal, Kind = selection.Kind });
    }

    // Prints the name and the sum of each group, and the id of each record where the report has details.
    private static byte[] Report(bool details, string field = "ledger.region", byte[]? table = null, string order = "Ascending")
    {
        byte[] report = ReportDocument.Open(table ?? Table()).InsertGroup(new("", field, order, Amount));
        return details ? Place(report) : report;
    }

    private static byte[] Place(byte[] report)
    {
        var doc = ReportDocument.Open(report);
        return doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", "Id", new(4000, 0, 1500, 240)) { Binding = "ledger.id" });
    }

    private static byte[] Nested(string band, string formula)
    {
        byte[] report = ReportDocument.Open(ReportDocument.Open(Table()).InsertGroup(new("", "ledger.region", "Ascending"))).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        return Whole(report, band, formula);
    }

    private static byte[] Whole(byte[] report, string section, string formula)
    {
        var doc = ReportDocument.Open(Script(report, "Whole", formula));
        int index = doc.Layout.Sections.ToList().FindIndex(s => s.Name.Equals(section, StringComparison.OrdinalIgnoreCase));
        return doc.InsertControl(new("", index, "Field", "Whole1", new(6000, 0, 3000, 240)) { Binding = "@Whole", BindingKind = "Formula" });
    }

    // A group on a formula, which RptStudio inserts only for some of the formulas that Crystal takes.
    private static byte[] OnFormula(byte[] table, string formula) => Script(Report(false, "@Band", Script(table, "Band", "{ledger.amount}")), "Band", formula);

    // The summary that ranks the groups gets the slot of the sum that the group has.
    internal static byte[] Rank(byte[] report, int count, bool bottom = false, string? others = null, int level = 0, string function = "Sum", byte operation = 0,
        string field = Amount, int parameter = 0, int? shareOf = null, string? caption = null, string? weight = null, bool sorted = true) => NativeReportFixture.ReplaceContents(report, "", stored =>
    {
        byte[] payload = ContentsCodec.Decode(stored);
        var records = TslvReader.ReadAll(payload);
        var definitions = records.Where(r => r.Tag == 127).ToList();
        int slot = definitions.FindIndex(r => r.Data[^1] == level + 1);
        Assert.True(NativeDatabaseFields.Nested(definitions[slot].Data, 126, out var body));
        var summary = NativeSummaryDefinition.Read(body)! with { Operation = operation, Parameter = parameter, ShareOf = shareOf };
        if (field[0] == '@') summary = summary with { Summarized = new(field, 1, StoredFormula.Read(records).ToList().FindIndex(f => f.Name == field[1..])) };
        else if (field != Amount) summary = summary with { Summarized = new(field, 0, ReportDocument.Open(report).Layout.DatabaseFields.ToList().IndexOf(field)) };
        if (weight != null) summary = summary with { Secondary = weight[0] == '@' ? new(weight, 1, StoredFormula.Read(records).ToList().FindIndex(f => f.Name == weight[1..])) :
            new(weight, 0, ReportDocument.Open(report).Layout.DatabaseFields.ToList().IndexOf(weight)) };
        byte[] definition = Frame(127, [.. summary.Encode(new(6, 8, 8)), .. definitions[slot].Data[^4..]]);

        var condition = records.Single(r => r.Tag == 229 && r.Data.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes($"@Group #{level + 1} Order")) >= 0);
        condition.ReadMutf8String(0, out int name);
        condition.ReadMutf8String(name + 6, out int first);
        int at = name + 6 + first;
        condition.ReadMutf8String(at + 4, out int gathered);
        byte[] ranked = Frame(229, [.. condition.Data[..at], .. UInt16(count), .. UInt16(others == null ? 1 : 0), .. String(others ?? "Others"), .. condition.Data[(at + 4 + gathered)..]]);
        byte[] sort = Frame(41, [.. String(caption ?? $"{function} of {field}"), GroupRanking.SummarySort, .. UInt16(slot), (byte)(bottom ? 0 : 1)]);
        sort[3] = 1;
        return ContentsCodec.Encode([.. NativeFieldPool.Splice(payload, [Replace(definitions[slot], definition), Replace(condition, ranked)]), .. sorted ? sort : []], stored);

        static (int, int, byte[]) Replace(TslvRecord record, byte[] with) => (record.StreamOffset, record.StreamOffset + 8 + record.Data.Length, with);
    });

    private static Task<string[]> Lines(byte[] report, JsonElement? rows = null, params string[] warnings) => GroupOrderPrintTests.Lines(report, rows ?? Rows(), warnings);

    [Theory]
    [InlineData(2, false, "Center 70.00 North 70.00")]
    [InlineData(3, false, "Center 70.00 North 70.00 East 40.00")]
    [InlineData(2, true, "South 10.00 West 30.00")]
    [InlineData(9, true, "South 10.00 West 30.00 East 40.00 Center 70.00 North 70.00")]
    public async Task ATopNLeavesTheOtherGroupsOutWithAndWithoutDetailLines(int count, bool bottom, string expected)
    {
        Assert.Equal(expected, string.Join(" ", await Lines(Rank(Report(false), count, bottom))));
        var names = Regions.Select(r => r.Region).ToHashSet();
        Assert.Equal(expected.Split(' ').Where(names.Contains), (await Lines(Rank(Report(true), count, bottom))).Where(names.Contains));
    }

    // The totals of the report count the groups that are left out too, as Crystal's do (SAP Knowledge Base 1212705).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReportTotalsKeepTheRecordsOfTheOtherGroups(bool details)
    {
        byte[] report = Report(details);
        foreach (string function in new[] { "Sum", "Average", "Count", "Minimum", "DistinctCount" })
            report = ReportDocument.Open(report).InsertGroupSummary(new(":g0", Amount, function, WholeReport: true));
        string[] expected = ["220.00", "36.67", "6.00", "10.00", "6.00"];
        Assert.Equal(expected, (await Lines(report))[^5..]);
        Assert.Equal(expected, (await Lines(Rank(report, 2)))[^5..]);
    }

    private const string OuterTotal = "The totals of Group 1 ({ledger.region}) count only the top 1 of Group 2 ({ledger.id}): RptStudio cannot add the groups that are left out.";

    // The total stands in a formula, and the outer group shows none of its own. North has records of 20 and 50.
    [Theory]
    [InlineData("Details", "Sum({ledger.amount}, {ledger.region})", "70.00", "50.00", true)]
    [InlineData("Group footer 1", "Sum({ledger.amount}, {ledger.region}) / Sum({ledger.amount}) * 100", "31.82", "22.73", true)]
    [InlineData("Page footer", "If Sum({ledger.amount}, {ledger.region}) > 0 Then 'some' Else 'none'", "some", "some", true)]
    [InlineData("Group header 0", "{@Twice} + 1", "141.00", "101.00", true)]
    [InlineData("Group header 1", "{@tWICE} + 1", "141.00", "101.00", true)]
    [InlineData("Group footer 0", "WhilePrintingRecords; Global NumberVar bal; bal := bal + Sum({ledger.amount}, {ledger.region}); ToText(bal, 0)", "220", "200", true)]
    [InlineData("Group footer 0", "WhilePrintingRecords; Global NumberVar bal; bal := bal + Sum((({ledger.amount})), {ledger.region} // by region\n); ToText(bal, 0)", "220", "200", true)]
    [InlineData("Details", "WhilePrintingRecords; Global NumberVar bal; bal := bal + {ledger.amount}; ToText(bal, 0)", "220", "200", false)]
    [InlineData("Details", "WhilePrintingRecords; Global NumberVar bal; // Average({ledger.amount}, {ledger.region})\nbal := bal + {ledger.amount}; ToText(bal, 0)", "220", "200", false)]
    [InlineData("Details", "If {ledger.amount} > 0 Then 'x := Sum({ledger.amount}, {ledger.region})' Else ''", "{ledger.region})", "{ledger.region})", false)]
    [InlineData("Details", "If {ledger.amount} > 0 Then 'Fields!Twice.Value' Else ''", "Fields!Twice.Value", "Fields!Twice.Value", false)]
    [InlineData("Details", "Sum({ledger.amount})", "220.00", "220.00", false)]
    [InlineData("Details", "Sum({ledger.amount}, {ledger.id}) * 3", "60.00", "150.00", false)]
    public async Task ATotalInAFormulaAroundATopNSaysWhatItCounts(string section, string formula, string all, string ranked, bool warns)
    {
        byte[] report = ReportDocument.Open(ReportDocument.Open(Table()).InsertGroup(new("", "ledger.region", "Ascending"))).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        report = Whole(Script(report, "Twice", "Sum({ledger.amount}, {ledger.region}) * 2"), section, formula);
        Assert.Contains(all, string.Join(' ', await Lines(report)).Split(' '));
        Assert.Contains(ranked, string.Join(' ', await Lines(Rank(report, 1, level: 1), null, warns ? [OuterTotal] : [])).Split(' '));
    }

    // The subreport leaves the records out before it counts, so the total of the whole report needs its scope in a formula too.
    [Theory]
    [InlineData("Details", "Sum({ledger.amount})", "220.00")]
    [InlineData("Group footer 0", "Sum({ledger.amount}, {ledger.region}) / Sum({ledger.amount}) * 100", "31.82")]
    [InlineData("Report footer", "{@Twice} + 1", "441.00")]
    [InlineData("Report header", "Count({ledger.id}) + 0.5", "6.50")]
    public async Task AReportTotalInAFormulaOfASubreportCountsEveryRecord(string section, string formula, string expected)
    {
        byte[] child = Whole(Script(Report(false), "Twice", "Sum({ledger.amount}) * 2"), section, formula);
        child = ReportDocument.Open(child).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        child = Select(child, "Record selection", "{ledger.amount} < {?Key}");
        foreach (byte[] report in new[] { child, Rank(child, 2) })
            Assert.Contains(expected, string.Join(' ', await Lines(Linked(report), LinkedRows([100]))).Split(' '));
    }

    // A specified order gives the group a column of its own.
    [Fact]
    public async Task ABalanceOfNamedGroupsAroundATopNSaysWhatItCounts()
    {
        byte[] report = Nested("Group footer 0", "WhilePrintingRecords; Global NumberVar bal; bal := bal + Sum({ledger.amount}, {ledger.region}); ToText(bal, 0)");
        report = GroupOrderPrintTests.SetOrder(report, "Specified", GroupOrderPrintTests.Named("Separate", GroupOrderPrintTests.Group("Up", "Equal", "North")));
        Assert.Contains("220", await Lines(report));
        Assert.Contains("200", await Lines(Rank(report, 1, level: 1), null, OuterTotal));
    }

    // Basic splits a line after an underscore, and a comment ends with its line, also where only a carriage return ends it.
    [Theory]
    [InlineData("Basic", "WhilePrintingRecords\nGlobal bal As Number\nbal = bal + Sum({ledger.amount}, _\n    {ledger.region})\nformula = ToText(bal, 0)")]
    [InlineData("Crystal", "WhilePrintingRecords; // The balance\rGlobal NumberVar bal; bal := bal + Sum({ledger.amount}, {ledger.region}); ToText(bal, 0)")]
    public async Task ABalanceOnSeveralLinesAroundATopNSaysWhatItCounts(string syntax, string formula)
    {
        byte[] report = Nested("Group footer 0", "'x'");
        var doc = ReportDocument.Open(report);
        report = doc.SetScript(new("", "Whole", syntax, "Auto", formula) { Ordinal = doc.Layout.Scripts.Single(s => s.Name == "Whole").Ordinal });
        Assert.Contains("220", await Lines(report));
        Assert.Contains("200", await Lines(Rank(report, 1, level: 1), null, OuterTotal));
    }

    // A total that no group of the print shows: in a hidden section, or around a group that the outer top N leaves out.
    [Fact]
    public async Task ATotalThatDoesNotPrintGivesNoWarning()
    {
        byte[] report = Nested("Details", "Sum({ledger.amount}, {ledger.region}) * 2");
        await Lines(Rank(report, 1, level: 1), null, OuterTotal);
        var doc = ReportDocument.Open(report);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        await Lines(Rank(doc.SetObjectFormat(new(new("", Section: details), [new("SectionSuppress", "true")])), 1, level: 1));

        // Only North has two groups inside, and East, with one, comes first.
        var rows = GroupOrderPrintTests.Rows([("East", 1, 100), ("North", 2, 20), ("North", 3, 10)]);
        report = Rank(ReportDocument.Open(report).InsertGroupSummary(new(":g0", Amount, "Sum")), 1, level: 1);
        await Lines(report, rows, OuterTotal);
        await Lines(Rank(report, 1), rows);
    }

    // The converted report leaves the records out before it counts for the group around them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheTotalOfAGroupAroundATopNSaysWhatItCounts(bool details)
    {
        const string Problem = OuterTotal;
        byte[] report = ReportDocument.Open(Report(details)).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        await Lines(Rank(report, 1, level: 1), null, Problem);
        // No group is left out, or no total is around them.
        await Lines(Rank(report, 2, level: 1));
        await Lines(Rank(report, 1));
        report = ReportDocument.Open(ReportDocument.Open(Table()).InsertGroup(new("", "ledger.region", "Ascending"))).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        await Lines(Rank(report, 1, level: 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATopNOfALinkedSubreportRanksTheRecordsOfEachLink(bool details)
    {
        byte[] child = ReportDocument.Open(Report(details)).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        child = Rank(Select(child, "Record selection", "{ledger.amount} < {?Key}"), 1);
        var names = Regions.Select(r => r.Region).ToHashSet();
        Assert.Equal(["Center", "East", "West"], (await Lines(Linked(child), LinkedRows([100, 45, 35]))).Where(names.Contains));
        Assert.Empty(await Lines(Linked(child), LinkedRows([1])));
    }

    // The report links the field of each of its records to the parameter of the subreport.
    private static byte[] Linked(byte[] child)
    {
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Integer)]));
        int details = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        parent = ReportDocument.Open(parent.InsertControl(new("", details, "Subreport", "Sub", new(0, 0, 9000, 300)) { Report = child, ReportName = "Sub.rpt" }));
        return parent.SetSubreportLink(new(parent.Layout.Sections[details].Objects.Single(o => o.Name == "Sub").Id, "Key", "ledger.id", "Add"));
    }

    private static byte[] SuppressBlank(byte[] report)
    {
        var doc = ReportDocument.Open(report);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: details), [new("SuppressBlankSection", "true")])));
        var sub = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Sub");
        return doc.SetObjectFormat(new(new("", sub.FormatIndex!.Value) { FormatDialog = true }, [new("SuppressBlankSubreport", "true")]));
    }

    private static JsonElement LinkedRows(int[] ids, IEnumerable<(string? Region, int Id, decimal Amount)>? records = null) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
    {
        ["rows"] = ids.Select(id => new Dictionary<string, object?> { ["ledger.id"] = id }), ["parameters"] = new { },
        ["subreports"] = new Dictionary<string, object?> { ["Sub.rpt"] = Rows(records).GetProperty("rows") }
    });

    // The search for blank subreports prepares the child of each record, also of those that the report leaves out.
    [Fact]
    public async Task ASubreportThatDoesNotPrintGivesNoWarning()
    {
        byte[] child = ReportDocument.Open(Nested("Group header 0", "Sum({ledger.amount}, {ledger.region}) * 2")).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        byte[] report = SuppressBlank(Linked(Rank(Select(child, "Record selection", "{ledger.amount} < {?Key}"), 1, level: 1)));
        // North has 20 and 50.
        await Lines(report, LinkedRows([100, 45]), OuterTotal);
        await Lines(Select(report, "Record selection", "{ledger.id} < 100"), LinkedRows([100, 45]));
    }

    // The child of the record that the report leaves out has a record of 0.
    [Fact]
    public async Task ASubreportThatDoesNotPrintDoesNotStopThePrint()
    {
        byte[] child = Script(Report(false), "Ratio", "100 / {ledger.amount}");
        child = ReportDocument.Open(child).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        child = Rank(Select(child, "Record selection", "{ledger.amount} >= {?Key}"), 1, field: "@Ratio");
        var rows = LinkedRows([0, 5], [("North", 1, 0), ("North", 2, 50), ("South", 3, 10)]);
        byte[] report = SuppressBlank(Linked(child));
        await Assert.ThrowsAsync<ArgumentException>(() => Lines(report, rows));
        Assert.Equal(["South", "10.00"], await Lines(Select(report, "Record selection", "{ledger.id} > 0"), rows));
    }

    // The group selection leaves out the record that fails, and the child has no other. It is not blank: it has an error.
    [Fact]
    public async Task ASubreportWithAnErrorIsNotBlank()
    {
        byte[] child = Script(Report(false), "Ratio", "CCur(100) / {ledger.amount}");
        child = ReportDocument.Open(child).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        byte[] report = SuppressBlank(Linked(Select(Select(child, "Record selection", "{ledger.amount} >= {?Key}"), "Group selection", "Sum({@Ratio}, {ledger.region}) > 100")));
        var rows = LinkedRows([0, 5], [("North", 1, 0), ("North", 2, 50)]);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Lines(report, rows));
        Assert.Contains("zero", error.Message);
        await Lines(Select(report, "Record selection", "{ledger.id} > 0"), rows);
    }

    [Theory]
    [InlineData("If {ledger.amount} > 45 Then 2 Else 1", 100)]
    [InlineData("WhileReadingRecords; If {ledger.amount} > 45 Then 2 Else 1", 100)]
    [InlineData("If {ledger.amount} > 15 Then 2 Else 1", 90)]
    public async Task AGroupOnAFormulaIsRankedAsAWhole(string formula, int expected) =>
        Assert.Equal(expected + ".00", Assert.Single((await Lines(Rank(OnFormula(Table(), formula), 1), Rows([("a", 1, 10m), ("b", 2, 20m), ("c", 3, 40m), ("d", 4, 30m)])))[1..]));

    // The best month has the highest sum of its days, not the best day.
    [Fact]
    public async Task AGroupOnAnIntervalIsRankedAsAWhole()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalStamps.rpt")));
        byte[] report = doc.InsertGroup(new("", "customer.since_date", "Ascending", "customer.customer_id") { Interval = "Monthly" });
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["rows"] = new[] { (4, "2026-01-05"), (5, "2026-02-05"), (3, "2026-02-08"), (6, "2026-03-05") }
            .Select(r => new Dictionary<string, object?> { ["customer.customer_id"] = r.Item1, ["customer.since_date"] = r.Item2 + "T00:00:00" }) });
        string[] all = await Lines(report, rows), best = await Lines(Rank(report, 1, field: "customer.customer_id"), rows);
        string Month(int month) => all.Single(l => l == new DateTime(2026, month, 1).ToString(PrintGroupNames.MonthlyPattern, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains(Month(2), best);
        Assert.DoesNotContain(Month(1), best);
        Assert.DoesNotContain(Month(3), best);
    }

    [Theory]
    [InlineData("Average", 1, "a")] // 40, 30, 3
    [InlineData("Count", 6, "c")]
    [InlineData("StdDev", 3, "b")]
    [InlineData("Variance", 2, "b")]
    [InlineData("Maximum", 4, "b")]
    [InlineData("Minimum", 5, "a")]
    [InlineData("DistinctCount", 9, "b")]
    [InlineData("Median", 13, "a")]
    public async Task EachSummaryRanksByItsOwnValue(string function, int operation, string expected)
    {
        var rows = Rows([("a", 1, 40m), ("b", 2, 58m), ("b", 3, 2m), ("c", 4, 3m), ("c", 5, 3m), ("c", 6, 3m)]);
        Assert.Equal(expected, (await Lines(Rank(Report(false), 1, function: function, operation: (byte)operation), rows))[0]);
    }

    [Theory]
    [InlineData("Sum", 0, "-{ledger.amount}", "South 10.00 West 30.00")]
    [InlineData("Sum", 0, "WhileReadingRecords; -{ledger.amount}", "South 10.00 West 30.00")]
    [InlineData("Maximum", 4, "If IsNull({ledger.region}) Then 0 Else 1 / {ledger.amount}", "South 10.00 North 70.00")]
    [InlineData("Maximum", 4, "{ledger.region}", "West 30.00 South 10.00")]
    public async Task ASummaryOfAFormulaRanksTheGroups(string function, int operation, string formula, string expected) =>
        Assert.Equal(expected, string.Join(" ", await Lines(Rank(Script(Report(false), "Turned", formula), 2, field: "@Turned", function: function, operation: (byte)operation))));

    [Fact]
    public async Task ASummaryThatIsKnownOnlyInPrintNamesTheGroup()
    {
        string[] all = await Lines(Report(false));
        const string Problem = "Group 1 ({ledger.region}) prints all its groups, not only the top 2: RptStudio cannot calculate the summary that ranks them.";
        Assert.Equal(all, await Lines(Rank(Script(Report(false), "Turned", "WhilePrintingRecords; {ledger.amount}"), 2, field: "@Turned"), null, Problem));
        // The footer prints the share too.
        Assert.Equal(all.Length, (await Lines(Rank(Report(false), 2, shareOf: 0, caption: "Percentage of Sum of ledger.amount"), null, Problem)).Length);
        // The sort does not match the summary that it points at.
        Assert.Equal(all, await Lines(Rank(Report(false), 2, caption: "Median of elsewhere"), null, Problem));
    }

    [Fact]
    public async Task TheOtherGroupsAsOneGroupIsNotPossibleYetAndSaysSo()
    {
        Assert.Equal(["Center", "70.00", "North", "70.00", "East", "40.00", "West", "30.00", "South", "10.00"], await Lines(Rank(Report(false), 2, others: "The rest"), null,
            "Group 1 ({ledger.region}) prints each group after the top 2 by itself: RptStudio cannot gather them as \"The rest\"."));
        Assert.Equal(10, (await Lines(Rank(Report(false), 5, others: "The rest"))).Length);
    }

    [Fact]
    public async Task TheOriginalOrderBesideATopNSaysThatItPrintsAscending()
    {
        byte[] report = ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        await Lines(Rank(GroupOrderPrintTests.Direct(report, 1, 2), 1), null,
            "Group 2 ({ledger.id}) prints in ascending order: RptStudio cannot print the original order in a report with a top or bottom N.");
    }

    // Each region has its own best city, and only the best region prints.
    [Fact]
    public async Task ATopNInsideATopNRanksWithinItsGroup()
    {
        byte[] report = ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        var rows = Rows([("North", 1, 10m), ("North", 2, 20m), ("South", 3, 25m), ("South", 4, 15m), ("South", 4, 11m), ("West", 5, 1m)]);
        string[] best = await Lines(Rank(Rank(report, 2), 1, level: 1), rows,
            "The totals of Group 1 ({ledger.region}) count only the top 1 of Group 2 ({ledger.id}): RptStudio cannot add the groups that are left out.");
        Assert.Equal(["South", "4", "26.00"], best[..3]);
        Assert.Contains("North", best);
        Assert.DoesNotContain("West", best);
        Assert.DoesNotContain("25.00", best);
        Assert.DoesNotContain("10.00", best);
    }

    [Fact]
    public async Task TheGroupSelectionLeavesItsGroupsOutBeforeTheTopN()
    {
        Assert.Equal(["North", "70.00", "East", "40.00"], await Lines(Rank(Select(Report(false), "Group selection", "Sum({ledger.amount}, {ledger.region}) < 70 or Count({ledger.id}, {ledger.region}) = 2"), 2)));
        Assert.Equal(["North", "70.00"], await Lines(Rank(Select(Report(false), "Group selection", "GroupNumber = 2"), 2)));
    }

    // Values that differ in the case of a letter only are ranked as they are grouped.
    [Fact]
    public async Task ANCountsTheGroupsThatPrint()
    {
        var rows = Rows([("north", 1, 10m), ("North", 2, 20m), ("South", 3, 5m), ("West", 4, 1m)]);
        int groups = (await Lines(Report(false), rows)).Length / 2;
        Assert.Equal(2, (await Lines(Rank(Report(false), 2), rows)).Length / 2);
        Assert.InRange(groups, 3, 4);
    }

    // The converted report reads a null as zero too when the report converts nulls.
    [Fact]
    public async Task AGroupWithoutAValueComesLast()
    {
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { ("a", (decimal?)null), ("b", 5m), ("c", 7m) }
            .Select((r, i) => new Dictionary<string, object?> { ["ledger.region"] = r.Item1, ["ledger.id"] = i, ["ledger.amount"] = r.Item2 }) });
        Assert.Equal("b", (await Lines(Rank(Report(false), 1, bottom: true, function: "Minimum", operation: 5), rows))[0]);
        Assert.Equal("c", (await Lines(Rank(Report(false), 1, function: "Minimum", operation: 5), rows))[0]);
    }

    // The selection takes its groups from all of them, and the N from those that are left.
    [Theory]
    [InlineData("GroupName({ledger.region}) <> \"Center\"")]
    [InlineData("GroupNumber <> 1")]
    public async Task AGroupSelectionByNameOrNumberComesBeforeTheTopN(string selection)
    {
        Assert.Equal("North 70.00 East 40.00", string.Join(" ", await Lines(Rank(Select(Report(false), "Group selection", selection), 2))));
        Assert.Equal(["North", "East"], (await Lines(Rank(Select(Report(true), "Group selection", selection), 2))).Where(l => char.IsLetter(l[0])));
    }

    // The group with the value that prints first, or the only one with a value.
    [Theory]
    [InlineData("Variance", 2)]
    [InlineData("StdDev", 3)]
    public async Task ASummaryThatPrintsBlankComesLast(string function, int operation) =>
        Assert.Equal("b", (await Lines(Rank(Report(false), 1, bottom: true, function: function, operation: (byte)operation), Rows([("a", 1, 5m), ("b", 2, 1m), ("b", 3, 3m)])))[0]);

    [Fact]
    public async Task AWeightedAverageWithoutAnyWeightComesLast()
    {
        // The weights of a add up to exactly 0.
        var rows = Rows([("a", 3, 0.1m), ("a", 2, 0.2m), ("a", 1, -0.3m), ("b", 10, 1m)]);
        var printed = await PrintedReport.RenderAsync(Rank(Report(false), 1, function: "WeightedAvg", operation: 12, field: "ledger.id", weight: Amount), rows);
        Assert.Equal("1 b", RunningTotalPrintTests.Lines(printed.Pdf)[0]);
    }

    // The variances of 1, 2, 4 and 1, 3, 4 are equal, and so are the averages of 5.5 with weights that are thirds.
    [Fact]
    public async Task EqualStatisticsKeepTheOrderOfTheGroups()
    {
        Assert.Equal("a", (await Lines(Rank(Report(false), 1, function: "Variance", operation: 2), Rows([("a", 1, 1m), ("a", 2, 2m), ("a", 3, 4m), ("b", 4, 1m), ("b", 5, 3m), ("b", 6, 4m)])))[0]);
        var printed = await PrintedReport.RenderAsync(Rank(Script(Report(false), "Weight", "{ledger.amount} / 3"), 1, function: "WeightedAvg", operation: 12, field: "ledger.id", weight: "@Weight"),
            Rows([("a", 5, 3m), ("a", 6, 3m), ("b", 3, 1m), ("b", 6, 5m)]));
        Assert.Equal("1 a", RunningTotalPrintTests.Lines(printed.Pdf)[0]);
    }

    // A report converted from Crystal Reports 8.5 names only the first field in the caption of the sort.
    [Theory]
    [InlineData("Weighted average of ledger.id with @Weight")]
    [InlineData("Weighted average of ledger.id")]
    public void TheWeightOfARankingStaysANumber(string caption)
    {
        byte[] report = Rank(Script(Report(false), "Weight", "{ledger.amount} / 3"), 1, function: "WeightedAvg", operation: 12, field: "ledger.id", weight: "@Weight", caption: caption);
        Assert.Contains("calculates with this formula and needs a number", Assert.Throws<ArgumentException>(() => Script(report, "Weight", "\"abc\"")).Message);
    }

    [Fact]
    public async Task AWeightThatNeedsTheOrderOfTheRecordsSaysThatNothingIsLeftOut()
    {
        byte[] report = Script(Report(false), "Weight", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        var printed = await PrintedReport.RenderAsync(Rank(report, 1, function: "WeightedAvg", operation: 12, field: "ledger.id", weight: "@Weight"), Rows());
        Assert.Contains("Group 1 ({ledger.region}) prints all its groups, not only the top 1: RptStudio cannot calculate the summary that ranks them.", printed.Warnings);
    }

    [Theory]
    [InlineData("Weighted average of ledger.id with ledger.amount", true)]
    [InlineData("Weighted average of ledger.id paid with ledger.amount", false)]
    [InlineData("Weighted average of ledger.id with ledger.region", false)]
    [InlineData("Weighted average of ledger.amount with ledger.id", false)]
    [InlineData("Weighted average of ledger.price with ledger.id", false)]
    [InlineData("Weighted average of ledger.id", true)]
    public async Task ASortWithTwoFieldsNamesBoth(string caption, bool ranked)
    {
        var printed = await PrintedReport.RenderAsync(Rank(Report(false), 1, function: "WeightedAvg", operation: 12, field: "ledger.id", weight: Amount, caption: caption), Rows());
        Assert.Equal(ranked, !printed.Warnings.Contains("Group 1 ({ledger.region}) prints all its groups, not only the top 1: RptStudio cannot calculate the summary that ranks them."));
    }

    // The footer that shows the weighted average is hidden, so only the ranking reads the weight.
    [Fact]
    public async Task ARankingSaysThatTheRowsLackItsWeight()
    {
        byte[] report = Script(Report(false), "Weight", "{ledger.amount} * 2");
        var doc = ReportDocument.Open(report);
        report = doc.SetObjectFormat(new(new("", Section: doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group footer", StringComparison.Ordinal))), [new("SectionSuppress", "true")]));
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { "a", "b" }.Select((region, i) => new Dictionary<string, object> { ["ledger.id"] = i + 1, ["ledger.region"] = region }) });
        var printed = await PrintedReport.RenderAsync(Rank(report, 1, function: "WeightedAvg", operation: 12, field: "ledger.id", weight: "@Weight"), rows);
        Assert.Contains(printed.Warnings, w => w.StartsWith("The rows have no column for ledger.amount", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1234567890.123456, 1234567890.123457)]
    [InlineData(0.1234567890123456, 0.1234567890123457)]
    public async Task AColumnRanksByAllItsDigits(double less, double more)
    {
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { ("a", less), ("b", more) }.Select((r, i) => new Dictionary<string, object> { ["ledger.id"] = i + 1, ["ledger.region"] = r.Item1, ["ledger.amount"] = r.Item2 }) });
        Assert.StartsWith("b", (await Lines(Rank(Report(false), 1), rows))[0]);
    }

    [Fact]
    public async Task ADistinctCountTellsLongNumbersApart()
    {
        var rows = Rows([("a", 1, 1m), ("a", 2, 2m), ("b", 3, 100000000000000000m), ("b", 4, 100000000000000001m), ("b", 5, 100000000000000002m)]);
        Assert.Equal("b", (await Lines(Rank(Report(false), 1, function: "DistinctCount", operation: 9), rows))[0]);
    }

    [Fact]
    public async Task TwoSpellingsOfOneNumberAreOneGroup()
    {
        byte[] report = ReportDocument.Open(Table()).InsertGroup(new("", Amount, "Ascending", "ledger.id"));
        var rows = Rows([("a", 50, 2.0m), ("b", 50, 2.00m), ("c", 60, 3m)]);
        // A group prints a number as the computer writes it.
        string two = 2.0m.ToString(System.Globalization.CultureInfo.CurrentCulture);
        Assert.Equal([two, "100.00", "3", "60.00"], await Lines(report, rows));
        Assert.Equal([two, "100.00"], await Lines(Rank(report, 1, field: "ledger.id"), rows));
        Assert.Equal([two, "100.00"], await Lines(Select(GroupOrderPrintTests.Direct(report, 0, 2), "Group selection", "Sum({ledger.id}, {ledger.amount}) > 80"), rows));
    }

    [Fact]
    public async Task AnErrorInTheRankingFormulaStopsThePrintWithTheNameOfTheFormula()
    {
        byte[] report = Rank(Script(Report(false), "Ratio", "1 / {ledger.amount}"), 1, field: "@Ratio");
        Assert.Equal("@Ratio on row 1: Division by zero.", (await Assert.ThrowsAsync<ArgumentException>(() => Lines(report, Rows([("a", 1, 0m), ("b", 2, -1m)])))).Message);
    }

    [Theory]
    [InlineData("Sum of ledger.id")]
    [InlineData("Sum of ledger.amountPaid")]
    public async Task ASortWithTheNameOfAnotherFieldRanksNothingAndSaysSo(string caption) =>
        Assert.Equal(await Lines(Report(false)), await Lines(Rank(Report(false), 2, caption: caption), null,
            "Group 1 ({ledger.region}) prints all its groups, not only the top 2: RptStudio cannot calculate the summary that ranks them."));

    [Fact]
    public async Task ASortWithALongerNameDoesNotRankByTheShorterOne()
    {
        byte[] report = Script(Script(Report(false), "Net", "-{ledger.amount}"), "Net paid", "{ledger.amount}");
        await Lines(Rank(report, 1, field: "@Net", caption: "Sum of @Net paid"), null,
            "Group 1 ({ledger.region}) prints all its groups, not only the top 1: RptStudio cannot calculate the summary that ranks them.");
    }

    // The two totals are equal but for the last digit of a quotient or a product, so the first of the two groups prints.
    [Theory]
    [InlineData("Sum", 0, "{ledger.amount} / 3", "1 1 1", "3")]
    [InlineData("Sum", 0, "{ledger.amount} / 3", "1 1 1 1", "4")]
    [InlineData("Sum", 0, "{ledger.amount} * 100", "0.29 0.71", "1")]
    [InlineData("Average", 1, "{ledger.amount} / 3", "1", "1 1 1")]
    [InlineData("Sum", 0, "{ledger.amount}", "0.1 0.2", "0.3")]
    public async Task EqualTotalsKeepTheOrderOfTheGroups(string function, int operation, string formula, string center, string north)
    {
        var rows = Rows(center.Split(' ').Select(a => ("Center", a)).Concat(north.Split(' ').Select(a => ("North", a)))
            .Select((r, i) => ((string?)r.Item1, i + 1, decimal.Parse(r.a, System.Globalization.CultureInfo.InvariantCulture))));
        foreach (bool bottom in new[] { false, true })
            Assert.Equal("Center", (await Lines(Rank(Script(Report(false), "Value", formula), 1, bottom, field: "@Value", function: function, operation: (byte)operation), rows))[0].Split(' ')[0]);
    }

    // The formula has the name of the column, of its table or of the summary.
    [Theory]
    [InlineData("amount")]
    [InlineData("ledger")]
    [InlineData("Sum")]
    public async Task ASortWithTheNameOfTheColumnDoesNotRankByTheFormula(string name)
    {
        byte[] report = Script(Report(false), name, "-{ledger.amount}");
        Assert.Equal("South 10.00", string.Join(" ", await Lines(Rank(report, 1, field: "@" + name))));
        await Lines(Rank(report, 1, field: "@" + name, caption: "Sum of ledger.amount"), null,
            "Group 1 ({ledger.region}) prints all its groups, not only the top 1: RptStudio cannot calculate the summary that ranks them.");
    }

    // Such an N is left in the file when the group gets another order. The group inside it keeps its own sort.
    [Fact]
    public async Task ANWithoutASortLeavesNoGroupOut()
    {
        byte[] report = Rank(ReportDocument.Open(Report(false)).InsertGroup(new("", "ledger.id", "Ascending", Amount)), 5, level: 1);
        Assert.Equal(await Lines(report), await Lines(Rank(report, 1, sorted: false)));
    }

    // 0.1 + 0.2 is as much as 0.3, so the first name comes first.
    [Fact]
    public async Task DecimalAmountsAddUpExactly() =>
        Assert.Equal("a", (await Lines(Rank(Report(false), 1), Rows([("a", 1, 0.3m), ("b", 2, 0.1m), ("b", 3, 0.2m)])))[0]);

    [Fact]
    public async Task ANullThatTheReportConvertsRanksAsAZero()
    {
        byte[] Converting(string function, byte operation) => GroupOrderPrintTests.ConvertNulls(Rank(Report(false), 1, function: function, operation: operation));
        // One value in a, two in b.
        Assert.Equal("b", (await Lines(Converting("DistinctCount", 9), Nulls(("a", 0m), ("a", null), ("b", 1m), ("b", 2m))))[0]);
        // A column of nulls only.
        Assert.Equal("a", (await Lines(Converting("Median", 13), Nulls(("a", null), ("b", null))))[0]);
        static JsonElement Nulls(params (string Region, decimal? Amount)[] rows) => JsonSerializer.SerializeToElement(new Dictionary<string, object>
            { ["rows"] = rows.Select((r, i) => new Dictionary<string, object?> { ["ledger.id"] = i + 1, ["ledger.region"] = r.Region, ["ledger.amount"] = r.Amount }) });
    }

    [Fact]
    public async Task AnNthLargestWithoutAnNIsTheLargest() =>
        Assert.Equal("b", (await Lines(Rank(Report(false), 1, function: "NthLargest", operation: 15), Rows([("a", 1, 5m), ("a", 2, 6m), ("b", 3, 7m)])))[0]);

    // The print engine gives a cross-tab or chart in a row of the report the records of that row that print.
    [Theory]
    [InlineData("Report footer", "ledger.id", "The cross-tab beside a field in the report header or footer counts")]
    [InlineData("Report footer", "ledger.region", "The chart beside a field in the report header or footer counts")]
    // A chart on the ranked group shows the groups that print, as in Crystal.
    [InlineData("Report footer", "ledger.id", null)]
    public async Task ACrossTabOrChartSaysWhatItCounts(string section, string category, string? warning)
    {
        byte[] report = ReportDocument.Open(Report(false)).InsertGroupSummary(new(":g0", Amount, "Sum", WholeReport: true));
        report = ReportDocument.Open(report).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        var doc = ReportDocument.Open(report);
        int band = doc.Layout.Sections.ToList().FindIndex(s => s.Name == section);
        report = warning?.Contains("cross-tab") == true ? doc.InsertCrossTab(new("", band, "Grid", 0, 400, ["ledger.region"], [category], Amount))
            : doc.InsertControl(new("", band, "Chart", "Bars", new(0, 400, 7200, 4320)) { Chart = new("Bar", category, [new(Amount)]) });
        await Lines(report);
        // North has two records.
        string rest = " only the top 1 of Group 2 ({ledger.id}): RptStudio cannot add the groups that are left out.";
        await Lines(Rank(report, 1, level: 1), null, ["The totals of Group 1 ({ledger.region}) count" + rest, .. warning == null ? Array.Empty<string>() : [warning + rest]]);
    }

    // The chart on the first group has the filter of that group, and the records that the second leaves.
    [Fact]
    public async Task AChartOnOneRankedGroupSaysThatAnotherLeavesRecordsOut()
    {
        byte[] report = ReportDocument.Open(ReportDocument.Open(Report(false)).InsertGroupSummary(new(":g0", Amount, "Sum", WholeReport: true))).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        var doc = ReportDocument.Open(report);
        report = doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer"), "Chart", "Bars", new(0, 400, 7200, 4320)) { Chart = new("Bar", "ledger.region", [new(Amount)]) });
        const string Rest = " only the top 1 of Group 2 ({ledger.id}): RptStudio cannot add the groups that are left out.";
        await Lines(Rank(Rank(report, 2), 1, level: 1), null, "The totals of Group 1 ({ledger.region}) count" + Rest, "The chart beside a field in the report header or footer counts" + Rest);
    }

    // The header with the chart fills the box, so the groups themselves do not print. The chart still shows only the ranked ones.
    [Theory]
    [InlineData("Sum", (byte)0, Amount)]
    [InlineData("Maximum", (byte)4, Amount)]
    [InlineData("Sum", (byte)0, "@Less")]
    public async Task AChartInAHeaderThatFillsAFixedSubreportShowsTheRankedGroups(string function, byte operation, string field)
    {
        var child = ReportDocument.Open(Script(Report(false), "Less", "-{ledger.amount}"));
        child = ReportDocument.Open(child.InsertControl(new("", child.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header"), "Chart", "Bars", new(0, 0, 7200, 4320))
            { Chart = new("Bar", "ledger.region", [new(Amount)]) }));
        int height = child.Layout.Sections.First(s => s.Name == "Report header").HeightTwips;
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Integer)]));
        parent = ReportDocument.Open(parent.InsertControl(new("", parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer"), "Subreport", "Sub", new(0, 0, 9000, height))
            { Report = Rank(child.SaveDesign(new()), 2, function: function, operation: operation, field: field), ReportName = "Sub.rpt" }));
        byte[] report = parent.SetObjectFormat(new(new("", parent.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Sub").FormatIndex!.Value), [new("CanGrow", "false")]));
        async Task<byte[]> Bars(IEnumerable<(string? Region, int Id, decimal Amount)> records)
        {
            var print = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new Dictionary<string, object>
            {
                ["rows"] = new[] { new Dictionary<string, int> { ["main.id"] = 1 } }, ["parameters"] = new { },
                ["subreports"] = new Dictionary<string, object> { ["Sub.rpt"] = Rows(records).GetProperty("rows") }
            }));
            Assert.Empty(print.Warnings);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(print.Pdf);
            return Assert.Single(pdf.GetPages().SelectMany(p => p.GetImages())).RawBytes.ToArray();
        }
        var all = GroupOrderPrintTests.Records;
        var first = all.GroupBy(r => r.Region).OrderByDescending(g => (function == "Sum" ? g.Sum(r => r.Amount) : g.Max(r => r.Amount)) * (field == Amount ? 1 : -1)).ThenBy(g => g.Key).Take(2).Select(g => g.Key).ToHashSet();
        Assert.Equal(await Bars(all.Where(r => first.Contains(r.Region))), await Bars(all));
        Assert.NotEqual(await Bars(all.Where(r => r.Region == first.First())), await Bars(all));
    }

    // The groups rank on a comparison with the linked value, so another group comes first in each subreport.
    [Fact]
    public async Task ATopNInALinkedSubreportRanksOnAFormulaWithTheLinkedValue()
    {
        byte[] table = Script(Table(), "Own", "{ledger.amount}");
        byte[] child = ReportDocument.Open(table).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "String" }));
        child = Script(ReportDocument.Open(child).InsertGroup(new("", "ledger.region", "Ascending", Amount)), "Own", "If {ledger.region} = {?Key} Then {ledger.amount} Else 0");
        child = Rank(child, 1, field: "@Own");
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("area", [new("name", TableColumnType.Text)]));
        int details = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        parent = ReportDocument.Open(parent.InsertControl(new("", details, "Subreport", "Sub", new(0, 0, 9000, 300)) { Report = child, ReportName = "Sub.rpt" }));
        byte[] report = parent.SetSubreportLink(new(parent.Layout.Sections[details].Objects.Single(o => o.Name == "Sub").Id, "Key", "area.name", "Add"));
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = new[] { "East", "South" }.Select(area => new Dictionary<string, string> { ["area.name"] = area }), ["parameters"] = new { },
            ["subreports"] = new Dictionary<string, object> { ["Sub.rpt"] = Rows().GetProperty("rows") }
        });
        string text = string.Join(' ', await Lines(report, rows));
        Assert.Contains("East 40.00", text);
        Assert.Contains("South 10.00", text);
        Assert.DoesNotContain("Center", text);
    }

    // Both reports have the parameter. The subreport has an answer of its own, or the list of the main report.
    [Theory]
    [InlineData(false, "If {ledger.region} = {?Area} Then {ledger.amount} Else 0", "West 30.00")]
    [InlineData(true, "If {ledger.region} In {?Area} Then {ledger.amount} Else 0", "South 10.00")]
    public async Task ATopNInASubreportRanksWithItsAnswer(bool list, string formula, string expected)
    {
        var area = new ParameterDefinition { Name = "Area", Type = "String", AllowMultipleValues = list };
        byte[] child = ReportDocument.Open(Script(Table(), "Own", "{ledger.amount}")).SetParameter(new("", "Create", Definition: area));
        child = Rank(Script(ReportDocument.Open(child).InsertGroup(new("", "ledger.region", "Ascending", Amount)), "Own", formula), 1, field: "@Own");
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Integer)]));
        parent = ReportDocument.Open(parent.SetParameter(new("", "Create", Definition: area)));
        byte[] report = parent.InsertControl(new("", parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Subreport", "Sub", new(0, 0, 9000, 300)) { Report = child, ReportName = "Sub.rpt" });
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = new[] { new Dictionary<string, int> { ["main.id"] = 1 } }, ["parameters"] = new { Area = list ? (object)new[] { "South" } : "East" },
            ["subreportParameters"] = list ? [] : new Dictionary<string, object> { ["Sub.rpt"] = new { Area = "West" } },
            ["subreports"] = new Dictionary<string, object> { ["Sub.rpt"] = Rows().GetProperty("rows") }
        });
        string text = string.Join(' ', await Lines(report, rows));
        Assert.Contains(expected, text);
        Assert.DoesNotContain("East", text);
    }

    [Fact]
    public async Task AGroupSelectionBesideAReadPassAsksForItsList()
    {
        byte[] child = ReportDocument.Open(Script(Table(), "Own", "{ledger.amount}")).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Regions", Type = "String", AllowMultipleValues = true }));
        child = Script(ReportDocument.Open(child).InsertGroup(new("", "ledger.region", "Ascending", Amount)), "Own", "WhileReadingRecords; {ledger.amount} * 2");
        child = Select(Rank(child, 1, field: "@Own"), "Group selection", "Sum({ledger.amount}, {ledger.region}) > 0 And {ledger.region} In {?Regions}");
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Integer)]));
        byte[] report = parent.InsertControl(new("", parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Subreport", "Sub", new(0, 0, 9000, 300)) { Report = child, ReportName = "Sub.rpt" });
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = new[] { new Dictionary<string, int> { ["main.id"] = 1 } }, ["subreports"] = new Dictionary<string, object> { ["Sub.rpt"] = Rows().GetProperty("rows") }
        });
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Lines(report, rows));
        Assert.Contains("Supply 'Regions'", error.Message);
    }

    // The summary reads a value that is calculated while the records are read, with the link. Only one of the rows has a note.
    [Fact]
    public async Task ATopNInALinkedSubreportReadsAColumnOfTheReadPass()
    {
        byte[] child = ReportDocument.Open(Table()).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        child = Script(Script(child, "Turned", "WhileReadingRecords; {ledger.amount} * {?Key}"), "Net", "{ledger.amount}");
        child = Rank(Script(ReportDocument.Open(child).InsertGroup(new("", "ledger.region", "Ascending", Amount)), "Net", "{@Turned} - 1"), 1, field: "@Net");
        var rows = System.Text.Json.Nodes.JsonNode.Parse(LinkedRows([-1]).GetRawText())!;
        rows["subreports"]!["Sub.rpt"]![0]!["ledger.note"] = "x";
        string text = string.Join(' ', await Lines(Linked(child), JsonSerializer.SerializeToElement(rows)));
        Assert.Contains("South 10.00", text);
        Assert.DoesNotContain("Center", text);
    }

    // RptStudio inserts neither in a group, so the test moves them there.
    [Theory]
    [InlineData(true, "The cross-tab in Group 1 ({ledger.region}) counts")]
    [InlineData(false, "The chart in Group 1 ({ledger.region}) counts")]
    public async Task ACrossTabOrChartInAGroupAroundATopNSaysWhatItCounts(bool grid, string warning)
    {
        byte[] report = ReportDocument.Open(ReportDocument.Open(Table()).InsertGroup(new("", "ledger.region", "Ascending"))).InsertGroup(new("", "ledger.id", "Ascending", Amount));
        var doc = ReportDocument.Open(report);
        int band = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        report = grid ? doc.InsertCrossTab(new("", band, "Grid", 0, 0, ["ledger.region"], ["ledger.id"], Amount))
            : doc.InsertControl(new("", band, "Chart", "Bars", new(0, 0, 7200, 4320)) { Chart = new("Bar", "ledger.region", [new(Amount)]) });
        report = Rank(report, 1, level: 1);
        var parsed = Majorsilence.Crystal.Parser.RptParser.Parse(new MemoryStream(report)).Report!;
        var from = parsed.Sections.Single(s => s.Type == Majorsilence.Crystal.Model.SectionType.ReportFooter);
        var to = parsed.Sections.Single(s => s.Type == Majorsilence.Crystal.Model.SectionType.GroupHeader && s.GroupLevel == 0);
        to.Objects.AddRange(from.Objects);
        from.Objects.Clear();
        to.HeightTwips = from.HeightTwips;
        var layout = ReportDocument.Open(report).Layout;
        var moved = layout.Sections[band].Objects;
        layout = layout with { Sections = [.. layout.Sections.Select(s => s with { Objects = s.FileIndex == parsed.Sections.IndexOf(to) ? moved : s.FileIndex == parsed.Sections.IndexOf(from) ? [] : s.Objects })] };
        var (_, warnings) = await RunningTotalPageFooterTests.RenderPipelineAsync(parsed, layout, System.Text.Json.Nodes.JsonNode.Parse(Rows().GetRawText())!.AsObject());
        Assert.Contains(warning + " only the top 1 of Group 2 ({ledger.id}): RptStudio cannot add the groups that are left out.", warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReportFooterStartsANewPageAfterTheLastGroupThatPrints(bool details)
    {
        byte[] report = Report(details);
        foreach (var (section, kind) in new[] { ("Page footer", "Field"), ("Report footer", "Text") })
        {
            var doc = ReportDocument.Open(report);
            var control = new NewControl("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == section), kind, kind, new(6000, 0, 1500, 240), "Closing");
            report = doc.InsertControl(kind == "Text" ? control : control with { Text = null, Binding = "ledger.id" });
        }
        var last = ReportDocument.Open(report);
        report = last.SetObjectFormat(new(new FormatTarget("", Section: last.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer")), [new("NewPageBefore", "true")]));
        foreach (byte[] printed in new[] { report, Rank(report, 2) })
            Assert.Contains("2 Closing", RunningTotalPrintTests.Lines((await PrintedReport.RenderAsync(printed, Rows())).Pdf));
    }

    [Fact]
    public async Task TheLastRecordIsTheLastThatPrints()
    {
        var doc = ReportDocument.Open(Script(Report(false), "End", "WhilePrintingRecords; If OnLastRecord Then \"last\" Else \"more\""));
        byte[] report = doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group footer")), "Field", "End", new(7000, 0, 1500, 240)) { Binding = "@End", BindingKind = "Formula" });
        Assert.Equal("Center 70.00 more East 40.00 more North 70.00 more South 10.00 more West 30.00 last", string.Join(" ", await Lines(report)));
        Assert.Equal("Center 70.00 more North 70.00 last", string.Join(" ", await Lines(Rank(report, 2))));
    }
}
