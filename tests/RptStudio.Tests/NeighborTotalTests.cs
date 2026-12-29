using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// The print pass reads the neighbors of a record in the printed order. A formula that also reads a summary or a running
// total took them from the order of the data, printed the smallest number there is where it found none, and had no
// GroupNumber.
public sealed class NeighborTotalTests
{
    private static readonly Dictionary<string, object>[] Ledger = new[] { ("South", 30), ("South", 5), ("West", 20), ("North", -50), ("North", 80), ("East", 7) }
        .Select((row, i) => new Dictionary<string, object> { ["ledger.id"] = i + 1, ["ledger.region"] = row.Item1, ["ledger.amount"] = row.Item2,
            ["ledger.fee"] = row.Item2 + 0.5 }).ToArray();

    // Printed order of the ids: East 6, North 4 and 5, South 1 and 2, West 3. The sums are 7, 30, 35 and 20, and 92 for all.
    private static readonly Lazy<ReportDocument> Grouped = new(() =>
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("region", TableColumnType.Text),
            new("amount", TableColumnType.Number), new("fee", TableColumnType.Decimal)]));
        doc = Open(Open(doc.InsertGroup(new("", "ledger.region", "Ascending"))).InsertRunningTotal(new("", "Run", "ledger.amount", "Sum")));
        foreach (var (name, type, text) in new[] { ("Twice", "Number", "{ledger.id} * 2"), ("Total", "Number", "Sum({ledger.amount}, {ledger.region})"), ("Before", "Number", "Previous({ledger.id})"),
            ("Price", "Currency", "CCur({ledger.fee})"), ("Day", "Date", "Date(2024, 3, 9 + {ledger.id})") })
            doc = Open(doc.SetScript(new("", name, "Crystal", type, text)));
        return doc;
    });

    private static ReportDocument Formula(ReportDocument doc, string section, string name, string text, int left, string syntax = "Crystal", string type = "String")
    {
        int at = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(section, StringComparison.OrdinalIgnoreCase));
        doc = Open(doc.SetScript(new("", name, syntax, type, text)));
        return Open(doc.InsertControl(new("", at, "Field", name, new(left, 0, 3000, 240)) { Binding = "@" + name, BindingKind = "Formula" }));
    }

    private static async Task<(string Text, IReadOnlyList<string> Warnings)> Print(ReportDocument doc, bool child = false)
    {
        if (!child) return await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = Ledger }));
        var main = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 6000)) { ReportName = "Lines.rpt", Report = doc.SaveDesign(new()) }));
        return await PrintAsync(main.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Ledger } }));
    }

    // What the formula, which returns text, printed between its brackets.
    private static string Shown(string text, string name) => string.Join(" ", Regex.Matches(text, "<" + name + "([^>]*)>").Select(m => m.Groups[1].Value));

    [Theory]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + Sum({ledger.amount}, {ledger.region}), 0)", "- 36 34 40 36 22")]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + Sum({ledger.amount}), 0)", "- 98 96 97 93 94")]
    [InlineData("if OnLastRecord then \"-\" else ToText(Next({ledger.id}) + Sum({ledger.amount}, {ledger.region}), 0)", "11 35 31 37 38 -")]
    [InlineData("if PreviousIsNull({ledger.id}) then \"-\" else ToText(Previous({ledger.id}) + Sum({ledger.amount}), 0)", "- 98 96 97 93 94")]
    [InlineData("if NextIsNull({ledger.id}) then \"-\" else ToText(Next({ledger.id}) + Sum({ledger.amount}), 0)", "96 97 93 94 95 -")]
    [InlineData("if OnFirstRecord then \"-\" else Previous({ledger.region}) & Maximum({ledger.region})", "- EastWest NorthWest NorthWest SouthWest SouthWest")]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + DistinctCount({ledger.region}), 0)", "- 10 8 9 5 6")]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({@Price}) + Sum({@Price}, {ledger.region}), 2)", "- $38.50 ($18.50) $116.50 $66.50 $26.00")]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}), 0) & ToText(Maximum({@Day}, {ledger.region}), \"/dd\")", "- 6/14 4/14 5/11 1/11 2/12")]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({@Twice}) + Sum({ledger.amount}), 0)", "- 104 100 102 94 96")]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + {@Total}, 0)", "- 36 34 40 36 22")]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + NthLargest(2, {ledger.amount}), 0)", "- 36 34 35 31 32")]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + PercentOfSum({ledger.amount}, {ledger.region}), 0)", "- 39 37 43 39 24")]
    [InlineData("ToText(GroupNumber * 100 + Sum({ledger.amount}, {ledger.region}), 0, \"\")", "107 230 230 335 335 420")]
    [InlineData("WhilePrintingRecords; if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + Sum({ledger.amount}), 0)", "- 98 96 97 93 94")]
    [InlineData("if PreviousValue({ledger.id}) = 5 then formula = \"five\" & ToText(Sum({ledger.amount}), 0) else formula = \"no\"", "no no no five92 no no", "Basic")]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + Sum((// all\n ({ledger.amount}))), 0)", "- 98 96 97 93 94")]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + Sum( // the {whole} (sum\n {ledger.amount}), 0)", "- 98 96 97 93 94")]
    // Words in a text or a comment are no totals, and an array has no records.
    [InlineData("if OnFirstRecord then \"Sum({ledger.id})\" else 'Sum(' & ToText(Previous({ledger.id}), 0) & \"){#Run}\" & ToText( Sum ( {ledger.amount} ), 0) // Sum(", "Sum({ledger.id}) Sum(6){#Run}92 Sum(4){#Run}92 Sum(5){#Run}92 Sum(1){#Run}92 Sum(2){#Run}92")]
    public async Task TheNeighborIsTheOneInThePrintedOrder(string formula, string printed, string syntax = "Crystal")
    {
        var doc = Formula(Grouped.Value, "Details", "F", formula, 3000, syntax);
        foreach (bool child in new[] { false, true })
        {
            var (text, warnings) = await Print(doc, child);
            string shown = string.Join(" ", text.Split('\n').Where(line => line is not ("East" or "North" or "South" or "West")));
            Assert.Equal(printed, shown);
            Assert.Empty(warnings);
        }
    }

    [Theory]
    [InlineData("Median({@Twice})")]
    [InlineData("Median({@Price})")]
    [InlineData("PercentOfSum({ledger.amount})")]
    [InlineData("PercentOfSum({ledger.amount}, {ledger.region}, {ledger.region})")]
    [InlineData("NthLargest(0, {ledger.amount})")]
    public async Task AnUnsupportedStatisticBesideANeighborStillWarns(string statistic)
    {
        var doc = Formula(Grouped.Value, "Details", "F",
            $"if OnFirstRecord then \"-\" else ToText(Previous({{ledger.id}}) + {statistic}, 0)", 3000);
        var (_, warnings) = await Print(doc);
        Assert.Contains(warnings, warning => warning.Contains("@F: print preview could not separate a total", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnsupportedStatisticOfMoneyStillWarns()
    {
        var doc = Formula(Grouped.Value, "Details", "F", "ToText(Median({@Price}), 2)", 3000);
        var (_, warnings) = await Print(doc);
        Assert.Contains(warnings, warning => warning.Contains("@F: print preview could not separate a total", StringComparison.Ordinal));
    }

    [Fact]
    public Task APreviousAmountAndATotalUseTheLocalDecimalSeparator() =>
        TheNeighborIsTheOneInThePrintedOrder("if OnFirstRecord then \"-\" else ToText(Previous({ledger.fee}) + Sum({ledger.fee}, {ledger.region}), 2)",
            $"- {38.5:F2} -{18.5:F2} {116.5:F2} {66.5:F2} {26:F2}");

    // Only the main report calculates a running total, and the report engine compiles every formula of a subreport but has no NextValue.
    [Theory]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + {#Run}, 0)", "- -37 41 72 73 94")]
    [InlineData("if NextIsNull({ledger.id}) then \"-\" else ToText(Next({ledger.id}), 0) & \"/\" & ToText({#Run}, 0) & \"/\" & ToText(Sum({ledger.amount}, {ledger.region}), 0)", "4/7/7 5/-43/30 1/37/30 2/67/35 3/72/35 -")]
    [InlineData("' Sum({ledger.amount}) is 92\nif NextIsNull({ledger.id}) then\nformula = \"-\"\nelse\nformula = ToText(NextValue({ledger.id}) + Sum({ledger.amount}), 0)\nend if", "96 97 93 94 95 -", "Basic")]
    public async Task TheMainReportReadsTheNeighborBesideATotal(string formula, string printed, string syntax = "Crystal")
    {
        var (text, warnings) = await Print(Formula(Grouped.Value, "Details", "F", formula, 3000, syntax));
        Assert.Equal(printed, string.Join(" ", text.Split('\n').Where(line => line is not ("East" or "North" or "South" or "West"))));
        Assert.Empty(warnings);
    }

    // A formula with both gives what a formula with the neighbor and one with the total give in the same section.
    [Theory]
    [InlineData("Page Header", "ToText(Sum({ledger.amount}, {ledger.region}), 0)")]
    [InlineData("Group Header", "ToText(Sum({ledger.amount}, {ledger.region}), 0)")]
    [InlineData("Group Footer", "ToText(Sum({ledger.amount}, {ledger.region}), 0)")]
    [InlineData("Report Footer", "ToText(Sum({ledger.amount}), 0)")]
    [InlineData("Page Footer", "ToText(Sum({ledger.amount}), 0)")]
    [InlineData("Group Header", "ToText({#Run}, 0)")]
    [InlineData("Group Footer", "ToText({#Run}, 0)")]
    [InlineData("Report Footer", "ToText({#Run}, 0)")]
    public async Task EverySectionReadsItsOwnRecord(string section, string total)
    {
        const string Neighbors = "(if PreviousIsNull({ledger.id}) then \"-\" else ToText(Previous({ledger.id}), 0)) & \"/\" & (if NextIsNull({ledger.id}) then \"-\" else ToText(Next({ledger.id}), 0))";
        var doc = Grouped.Value;
        doc = Formula(doc, section, "A", "\"<A\" & " + Neighbors + " & \">\"", 2500);
        doc = Formula(doc, section, "B", "\"<B\" & " + total + " & \">\"", 5500);
        doc = Formula(doc, section, "C", "\"<C\" & " + Neighbors + " & \":\" & " + total + " & \">\"", 8500);
        var (text, warnings) = await Print(doc);
        var (neighbors, totals) = (Shown(text, "A").Split(' '), Shown(text, "B").Split(' '));
        Assert.Contains(neighbors, n => n != "-/-" && n.Length == 3);
        Assert.Equal(string.Join(" ", neighbors.Zip(totals, (a, b) => a + ":" + b)), Shown(text, "C"));
        Assert.Empty(warnings);
    }

    // A formula can also name the one that reads the neighbor, and that one can have a place of its own.
    [Theory]
    [InlineData("if OnFirstRecord then \"-\" else ToText({@Before} + 1, 0)", "- 7 5 6 2 3")]
    [InlineData("if OnFirstRecord then \"-\" else ToText({@Before} + Sum({ledger.amount}), 0)", "- 98 96 97 93 94")]
    [InlineData("if OnFirstRecord then \"-\" else ToText({@Again} + Next({ledger.amount}), 0)", "- 86 34 10 21 ")]
    [InlineData("ToText({@Place} * 100 + Sum({ledger.amount}, {ledger.region}), 0, \"\")", "107 230 230 335 335 420")]
    public async Task ACalledFormulaReadsThePrintedOrderToo(string formula, string printed)
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Again", "Crystal", "Number", "{@Before}")));
        doc = Formula(Open(doc.SetScript(new("", "Place", "Crystal", "Number", "GroupNumber"))), "Details", "F", "\"<F\" & (" + formula + ") & \">\"", 3000);
        foreach (string? placed in new[] { null, "Before", "Place", "Again" })
        {
            var used = placed == null ? doc : Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", placed, new(7000, 0, 3000, 240)) { Binding = "@" + placed, BindingKind = "Formula" }));
            foreach (bool child in new[] { false, true })
            {
                var (text, warnings) = await Print(used, child);
                // The last record has no next one, and the null ends the formula.
                Assert.Equal(printed, Shown(text, "F"));
                Assert.Empty(warnings);
            }
        }
    }

    // A formula with an input that the print pass cannot give keeps what the report engine has for it, and a message names
    // it. The others print as they do without it.
    [Theory]
    [InlineData("ToText({@Place} + {@Row}, 0)", "RecordNumber")]
    [InlineData("WhilePrintingRecords; NumberVar k; k := k + 1; ToText({@Before} + {@Row} + k, 0)", "RecordNumber")]
    [InlineData("if {ledger.id} = 1 then \"-\" else ToText({@Before} + {@Row}, 0)", "RecordNumber")]
    [InlineData("if {@Change} > 0 then \"up\" else \"no\"", "{ledger.id} * 10")]
    // Its own neighbor beside a total, and an order after a formula without a place.
    [InlineData("if OnFirstRecord or {ledger.id} = 1 then \"-\" else ToText(Previous({ledger.id}) + Sum({ledger.amount}) + {@Row}, 0)", "RecordNumber")]
    [InlineData("EvaluateAfter({@Twice}); if {ledger.id} = 1 then \"-\" else ToText({@Before}, 0)", "RecordNumber")]
    public async Task OnlyTheFormulaWithAnUnknownInputLosesItsPlace(string formula, string input)
    {
        var doc = Open(Open(Grouped.Value.SetScript(new("", "Place", "Crystal", "Number", "GroupNumber"))).SetScript(new("", "Row", "Crystal", "Number", input)));
        doc = Open(doc.SetScript(new("", "Change", "Crystal", "Number", "if OnFirstRecord then 0 else {@Row} - Previous({ledger.id})")));
        foreach (string placed in new[] { "Place", "Before", "Row", "Change" }.Where(name => name != "Change" || formula.Contains(name)))
            doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", placed, new(9000, 0, 300, 240)) { Binding = "@" + placed, BindingKind = "Formula" }));
        doc = Formula(doc, "Details", "Counter", "WhilePrintingRecords; NumberVar n; n := n + 1; \"<C\" & ToText(n, 0) & \">\"", 0);
        doc = Formula(doc, "Details", "Near", "\"<N\" & (if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}), 0)) & \">\"", 6000);
        var (printed, warnings) = await Print(Formula(doc, "Details", "F", formula, 3000));
        Assert.Equal("1 2 3 4 5 6", Shown(printed, "C"));
        Assert.Equal("- 6 4 5 1 2", Shown(printed, "N"));
        Assert.Contains("@F: ", Assert.Single(warnings));
    }

    // A formula can be in the print pass only because one that names a neighbor comes after it.
    [Fact]
    public async Task AFormulaThatAnotherOneWaitsForLosesNothingElse()
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Row", "Crystal", "Number", "RecordNumber")));
        doc = Open(doc.SetScript(new("", "Double", "Crystal", "Number", "{@Row} * 2")));
        foreach (string placed in new[] { "Row", "Double" })
            doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", placed, new(9000, 0, 300, 240)) { Binding = "@" + placed, BindingKind = "Formula" }));
        doc = Formula(doc, "Details", "Near", "\"<N\" & (if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + Sum({ledger.amount}), 0)) & \">\"", 6000);
        var (text, warnings) = await Print(Formula(doc, "Details", "F", "EvaluateAfter({@Double}); if {ledger.id} = 1 then \"-\" else ToText({@Before}, 0)", 3000));
        Assert.Equal("- 98 96 97 93 94", Shown(text, "N"));
        Assert.Collection(warnings, w => Assert.StartsWith("Print variables: @Double: ", w), w => Assert.StartsWith("Print variables: @F: ", w));
    }

    // In Basic, Next closes a loop. A formula with one still has its own value, that of the formula engine.
    [Fact]
    public async Task ABasicLoopReadsNoNeighbor()
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Loop", "Basic", "Number", "Dim i As Number\nDim t As Number\nFor i = 1 To 3\n t = t + {@Twice}\nNext i\nformula = t")));
        foreach (string placed in new[] { "Twice", "Loop" })
            doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", placed, new(9000, 0, 300, 240)) { Binding = "@" + placed, BindingKind = "Formula" }));
        var (text, warnings) = await Print(Formula(doc, "Details", "F", "WhilePrintingRecords; NumberVar n; n := n + {@Loop}; \"<F\" & ToText(n, 0) & \">\"", 3000));
        Assert.Equal("36 60 90 96 108 126", Shown(text, "F"));
        Assert.Empty(warnings);
    }

    // A Suppress formula that reads GroupNumber through another formula also hides an object that can grow.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASuppressFormulaReadsAPlacedGroupNumber(bool grows)
    {
        var doc = Formula(Open(Grouped.Value.SetScript(new("", "Place", "Crystal", "Number", "GroupNumber"))), "Details", "Counter", "WhilePrintingRecords; NumberVar n; n := n + 1; \"<C\" & ToText(n, 0) & \">\"", 0);
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "Place", new(9000, 0, 1000, 240)) { Binding = "@Place", BindingKind = "Formula" }));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Text", "Note", new(4000, 0, 2000, 240)) { Text = "<Tnote>" }));
        int format = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Note").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", format), [new("Suppress", Formula: "{@Place} = 2", Syntax: "Crystal"), new("CanGrow", grows ? "true" : "false")])));
        var (text, warnings) = await Print(doc);
        Assert.Equal("1 2 3 4 5 6", Shown(text, "C"));
        Assert.Equal(4, Regex.Count(text, "<Tnote>"));
        Assert.Empty(warnings);
    }

    // The report has the ids 1 to 4 in the order of these letters, and they arrive in another order.
    [Theory]
    [InlineData("if OnFirstRecord then 0 else Previous({customer.customer_id}) + Sum({customer.customer_id})", "0 11 12 13")]
    [InlineData("if OnFirstRecord then 0 else {@Before} + 1", "0 2 3 4")]
    [InlineData("if OnFirstRecord then 0 else {@Again} + Sum({customer.customer_id})", "0 11 12 13")]
    public async Task AFormulaInATextObjectReadsThePrintedOrder(string formula, string printed)
    {
        var doc = Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedPrintCounter.rpt")));
        var embedded = doc.Layout.Scripts.Single(s => s.Name == "SelectedSequence");
        doc = Open(Open(doc.SetScript(new("", "Before", "Crystal", "Number", "Previous({customer.customer_id})"))).SetScript(new("", "Again", "Crystal", "Number", "{@Before}")));
        doc = Open(Open(doc.SetScript(new("", embedded.Name, "Crystal", "Number", formula) { Ordinal = embedded.Ordinal })).InsertGroup(new("", "customer.account_code", "Ascending")));
        foreach (string? placed in new[] { null, "Before", "Again" })
        {
            var used = placed == null ? doc : Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", placed, new(9000, 0, 1500, 240)) { Binding = "@" + placed, BindingKind = "Formula" }));
            var (text, warnings) = await PrintAsync(used.SaveDesign(new()), JsonSerializer.SerializeToElement(new
            {
                rows = new[] { (3, "C"), (2, "B"), (1, "A"), (4, "D") }.Select(r => new Dictionary<string, object> { ["customer.customer_id"] = r.Item1, ["customer.account_code"] = r.Item2 }),
                subreports = new Dictionary<string, object[]> { ["/1"] = [] }
            }));
            Assert.Equal(printed, string.Join(" ", Regex.Matches(text, @"SEQLEFT ([0-9]+)[.,]00 SEQMIDDLE \1[.,]00 SEQEND").Select(m => m.Groups[1].Value)));
            Assert.Empty(warnings);
        }
    }

    // The text shows the value of the report engine, which has no GroupNumber, and the message says so.
    [Fact]
    public async Task AFormulaInATextObjectThatCannotRunIsNamed()
    {
        var doc = Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedPrintCounter.rpt")));
        var embedded = doc.Layout.Scripts.Single(s => s.Name == "SelectedSequence");
        doc = Open(Open(doc.SetScript(new("", "Line", "Crystal", "Number", "{customer.customer_id} * 10"))).SetScript(new("", "Change", "Crystal", "Number", "GroupNumber + {@Line}")));
        doc = Open(Open(doc.SetScript(new("", embedded.Name, "Crystal", "Number", "{@Change} + 1") { Ordinal = embedded.Ordinal })).InsertGroup(new("", "customer.account_code", "Ascending")));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "Line", new(9000, 0, 1500, 240)) { Binding = "@Line", BindingKind = "Formula" }));
        var (_, warnings) = await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object> { ["customer.customer_id"] = 1, ["customer.account_code"] = "A" } }, subreports = new Dictionary<string, object[]> { ["/1"] = [] }
        }));
        Assert.Contains(warnings, w => w.Contains("@SelectedSequence: @Change refers to @Line", StringComparison.Ordinal));
        // Its font rules follow that value, so they keep the stored font.
        Assert.All(warnings.Skip(1), w => Assert.Contains("It needs @SelectedSequence. Print preview uses the stored setting.", w));
    }

    // Its own total gives way to a formula that has the name already, and that one stays a formula as any other.
    [Theory]
    [InlineData("GroupNumber", "{ledger.region}", "93 94 94 95 95 96", "East North North South South West")]
    [InlineData("if OnFirstRecord then 0 else ToNumber({@RptStudioPrintedTotal1})", "ToText(if OnFirstRecord then 0 else Previous({ledger.id}), 0)", "92 98 96 97 93 94", "0 6 4 5 1 2")]
    public async Task AFormulaWithTheNameOfATotalKeepsItsValue(string first, string named, string sums, string values)
    {
        var doc = Open(Grouped.Value.SetScript(new("", "RptStudioPrintedTotal1", "Crystal", "String", named)));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "Named", new(9000, 0, 1500, 240)) { Binding = "@RptStudioPrintedTotal1", BindingKind = "Formula" }));
        doc = Formula(doc, "Details", "R", "\"<R\" & {@RptStudioPrintedTotal1} & \">\"", 0);
        var (text, warnings) = await Print(Formula(doc, "Details", "F", "\"<F\" & ToText((" + first + ") + Sum({ledger.amount}), 0) & \">\"", 3000));
        Assert.Equal(sums, Shown(text, "F"));
        Assert.Equal(values, Shown(text, "R"));
        Assert.Empty(warnings);
    }

    // The report engine has no summary of the group before. The message names the formula.
    [Theory]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({@Total}), 0)", "@Total ")]
    [InlineData("if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}), 0) & Mode({ledger.region})", "@F: ")]
    public async Task AValueThatIsNotKnownGivesAMessage(string formula, string name)
    {
        var (_, warnings) = await Print(Formula(Grouped.Value, "Details", "F", formula, 3000));
        Assert.Contains(name, Assert.Single(warnings));
    }

    // In the order of the data, the first of these divides by zero in no record and the second in one.
    [Fact]
    public async Task ADivisionByZeroIsFoundWithTheSameNeighbor()
    {
        ReportDocument Divided(string neighbor, int add) => Formula(Grouped.Value, "Details", "F",
            $"ToText(if {neighbor}IsNull({{ledger.id}}) then 0 else 60 / ({neighbor}({{ledger.id}}) + {add} - Sum({{ledger.amount}}, {{ledger.region}})), 0)", 3000);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(Divided("Previous", 30)));
        Assert.Equal("@F: Division by zero.", error.Message);
        var (text, warnings) = await Print(Divided("Previous", 27));
        Assert.Equal("0 20 60 -20 -9 7", string.Join(" ", text.Split('\n').Where(line => line is not ("East" or "North" or "South" or "West"))));
        Assert.Empty(warnings);
    }

    // Two placements of one formula and two formulas share one total.
    [Fact]
    public async Task OneTotalServesEveryFormulaThatReadsIt()
    {
        const string Text = "if OnFirstRecord then \"-\" else ToText(Previous({ledger.id}) + Sum({ledger.amount}), 0)";
        var doc = Formula(Formula(Grouped.Value, "Details", "F", Text, 0), "Details", "G", "\"g\" & (" + Text + ")", 3000);
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "Again", new(6000, 0, 3000, 240)) { Binding = "@F", BindingKind = "Formula" }));
        doc = Formula(doc, "Details", "Alone", "ToText({@Total}, 0)", 9000);
        var (text, warnings) = await Print(doc);
        Assert.Equal("- g- - 7|98 g98 98 30|96 g96 96 30|97 g97 97 35|93 g93 93 35|94 g94 94 20",
            string.Join("|", text.Split('\n').Where(line => line.Contains(" g"))));
        Assert.Empty(warnings);
    }
}
