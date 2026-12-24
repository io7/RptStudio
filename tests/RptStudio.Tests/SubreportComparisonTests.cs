using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// The answers of a subreport are known only when it opens. The report engine compares with them then, and the read pass
// calculates its columns. Groups, conditions and the parent's print read a formula before that.
public sealed class SubreportComparisonTests
{
    private static readonly (string City, int Amount)[] Sales = [("Oslo", 10), ("Bergen", 200), ("Rome", 40)];
    private static readonly object Answers = new { Word = "Oslo", Limit = 2, From = "2026-01-15" };

    private static ReportDocument Report(params (string Name, string Type, string Text)[] formulas)
    {
        var doc = Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        foreach (var (name, type) in new[] { ("Word", "String"), ("Limit", "Number"), ("From", "Date") }) doc = Parameter(doc, new() { Name = name, Type = type });
        foreach (var (name, type, text) in formulas) doc = Open(doc.SetScript(new("", name, "Crystal", type, text)));
        return Place(doc, "Details", "City", "sales.city", null, 0);
    }

    // The editor offers a number group for a formula of numbers. Its text can change afterwards.
    private static ReportDocument GroupBy(ReportDocument doc, string name, string text)
    {
        doc = Open(doc.SetScript(new("", name, "Crystal", "Number", "{sales.amount}")));
        doc = Open(doc.InsertGroup(new("", "@" + name, "Ascending", "sales.amount")));
        return Open(doc.SetScript(new("", name, "Crystal", "Number", text) { Ordinal = doc.Layout.Scripts.Single(s => s.Name == name).Ordinal }));
    }

    private static ReportDocument Inside(ReportDocument child, bool onDemand = false)
    {
        var main = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 600)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) }));
        main = Place(main, "Report footer", "Id", "main.id", null, 0);
        return !onDemand ? main : Open(main.SetObjectFormat(new(new("", main.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").FormatIndex!.Value), [new("OnDemand", "true")])));
    }

    private static async Task<string> Print(ReportDocument doc, object? answers = null, (string City, int Amount)[]? sales = null)
    {
        var rows = (sales ?? Sales).Select(r => new Dictionary<string, object> { ["sales.city"] = r.City, ["sales.amount"] = r.Amount }).ToArray();
        bool child = doc.Layout.Subreports.Count > 0;
        object data = child ? new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 7 } }, subreports = new { Lines = rows }, subreportParameters = new { Lines = answers ?? Answers } }
            : new { rows, parameters = answers ?? Answers };
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
        return Regex.Replace(PrintedReport.ReadPage(print.Pdf, 1).Text, @"\s+", " ").Trim();
    }

    [Theory]
    [InlineData("If {sales.city} = {?Word} Then 1 Else 2")]
    [InlineData("If {@Town} = {?Word} Then 1 Else 2")]
    [InlineData("If {@ReadTown} = \"Oslo\" Then 1 Else 2")]
    public async Task ASubreportKeepsTheGroupsOfAComparison(string text)
    {
        var doc = GroupBy(Report(("Town", "String", "{sales.city}"), ("ReadTown", "String", "WhileReadingRecords; {sales.city}")), "Part", text);
        // The group name shows a whole number without decimals, as for a column.
        Assert.Equal("1 Oslo 10.00 2 Bergen Rome 240.00 7.00", await Print(Inside(doc)));
        Assert.Equal("1 Oslo 10.00 2 Bergen Rome 240.00", await Print(doc));
    }

    [Theory]
    [InlineData("{@ReadTown} > \"P\"", "Oslo Bergen 7.00")]
    [InlineData("If IsNull({@ReadTown}) Then True Else {@ReadTown} > \"P\"", "Oslo Bergen 7.00")]
    [InlineData("{@Part} = 1", "Bergen Rome 7.00")]
    [InlineData("{sales.city} = {?Word}", "Bergen Rome 7.00")]
    public async Task ASectionConditionHidesOnlyTheRecordsThatItNames(string condition, string expected)
    {
        var doc = Report(("ReadTown", "String", "WhileReadingRecords; {sales.city}"), ("Part", "Number", "If {sales.city} = {?Word} Then 1 Else 2"));
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", Formula: condition, Syntax: "Crystal")])));
        Assert.Equal(expected, await Print(Inside(doc)));
    }

    [Fact]
    public async Task AnOnDemandSubreportStopsNoPrint()
    {
        var doc = Select(Report(), "{sales.city} > \"A\" And 100 / {sales.amount} > 0");
        (string, int)[] sales = [("Oslo", 0), ("Rome", 40)];
        Assert.EndsWith("7.00", await Print(Inside(doc, onDemand: true), sales: sales));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(Inside(doc), sales: sales));
        Assert.Contains("Division by zero", error.Message);
    }

    // The converter reads a compared text as a number where the formula also calculates.
    [Theory]
    [InlineData("If {sales.city} = {?Word} Then 100 / {sales.amount} Else 0", "Oslo 10.00 Bergen 0.00 Rome 0.00")]
    [InlineData("If {?Word} = {@Town} Then {sales.amount} - 1 Else 0", "Oslo 9.00 Bergen 0.00 Rome 0.00")]
    [InlineData("If {sales.city} > {?Word} Then {sales.amount} * 2 Else -{sales.amount}", "Oslo -10.00 Bergen -200.00 Rome 80.00")]
    [InlineData("Select {sales.city} Case {?Word}: 3 - 1 Default: 0", "Oslo 2.00 Bergen 0.00 Rome 0.00")]
    [InlineData("If {sales.city} = {?Word} Then\n formula = 100 / {sales.amount}\nElse\n formula = 0\nEnd If", "Oslo 10.00 Bergen 0.00 Rome 0.00")]
    public async Task AComparisonInASubreportCanCalculate(string text, string expected)
    {
        var doc = Report(("Town", "String", "{sales.city}"));
        doc = Open(doc.SetScript(new("", "Rate", text.Contains("formula") ? "Basic" : "Crystal", "Number", text)));
        doc = Place(doc, "Details", "Rate", "@Rate", "Formula", 4000);
        Assert.Equal(expected, await Print(doc));
        Assert.Equal(expected + " 7.00", await Print(Inside(doc)));
        // A selection or a condition that shares a formula with it, and a record that the selection removes, change nothing.
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", Formula: "Formula = IsNull({@Town})", Syntax: "Basic")])));
        doc = Select(Open(doc.SetScript(new("", "Net", "Crystal", "Number", "{sales.amount}"))), "{@Net} > 0");
        Assert.Equal(expected + " 7.00", await Print(Inside(doc), sales: [("Oslo", 0), .. Sales]));
    }

    // A code with zeros in front is not the number.
    [Theory]
    [InlineData("If {sales.city} = {?Word} Then Round({sales.amount}, 1) Else 0", "0050 10.00 0200 0.00 50 0.00")]
    [InlineData("If {sales.city} = {?Word} Then 1 Else -1", "0050 1.00 0200 -1.00 50 -1.00")]
    public async Task AComparisonInASubreportTellsCodesApart(string text, string expected)
    {
        var doc = Place(Report(("Rate", "Number", text)), "Details", "Rate", "@Rate", "Formula", 4000);
        (string, int)[] codes = [("0050", 10), ("0200", 200), ("50", 7)];
        Assert.Equal(expected, await Print(doc, new { Word = "0050", Limit = 2 }, codes));
        Assert.Equal(expected + " 7.00", await Print(Inside(doc), new { Word = "0050", Limit = 2 }, codes));
    }

    // The report engine drops an error of a subreport's rows, and the subreport with it.
    [Fact]
    public async Task AnErrorOfTheReadPassInASubreportNamesItsFormula()
    {
        var doc = Inside(Place(Report(("Rate", "Number", "WhileReadingRecords; 100 / {sales.amount}")), "Details", "Rate", "@Rate", "Formula", 4000));
        Assert.Contains("Oslo 10.00", await Print(doc));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(doc, sales: [("Oslo", 0), ("Rome", 40)]));
        Assert.Contains("@Rate: Division by zero", error.Message);
    }

    [Theory]
    [InlineData("If {?Word} > \"M\" Then \"South\" Else \"North\"", "South")]
    [InlineData("BeforeReadingRecords; NumberVar b := 7; ToText(b, 0)", "7")]
    [InlineData("If IsNull({sales.city}) Then \"No sales\" Else If {sales.city} = {?Word} Then \"Home\" Else \"Away\"", "No sales")]
    [InlineData("If IsNull({sales.city}) Then \"No sales\" Else If {sales.city} > \"M\" Then \"Late\" Else \"Early\"", "No sales")]
    public async Task AFormulaWithoutAFieldPrintsWithoutARecord(string text, string expected)
    {
        var doc = Report(("Title", "String", text), ("Part", "Number", "If {sales.city} = {?Word} Then 1 Else 2"));
        doc = Place(Place(doc, "Report footer", "Title", "@Title", "Formula", 6000), "Details", "Part", "@Part", "Formula", 3000);
        doc = Select(doc, "{sales.amount} > 1000");
        Assert.Contains(expected, await Print(doc));
        Assert.Contains(expected, await Print(Inside(doc)));
    }

    // The report engine takes an answer without seconds, so the formulas do too.
    [Theory]
    [InlineData("2026-01-15T08:30", "WhileReadingRecords; ")]
    [InlineData("1/15/2026 8:30 AM", "WhileReadingRecords; ")]
    [InlineData("2026-01-15T08:30", "")]
    public async Task ADateTimeAnswerNeedsNoSeconds(string stamp, string time)
    {
        var doc = Parameter(Report(), new() { Name = "Stamp", Type = "DateTime" });
        doc = Open(doc.SetScript(new("", "Hour", "Crystal", "Number", time + "Hour({?Stamp})")));
        doc = Open(doc.SetScript(new("", "Amount", "Crystal", "String", "ToText({sales.amount}, 0, \"\")")));
        doc = Place(Place(doc, "Details", "Hour", "@Hour", "Formula", 4000), "Details", "Amount", "@Amount", "Formula", 6000);
        Assert.Equal("Oslo 8.00 10", await Print(doc, new { Word = "Oslo", Limit = 2, Stamp = stamp }, [("Oslo", 10)]));
    }

    // The mark for a print without a record is no cell of the data: a report at the limit still prints.
    [Fact]
    public async Task ATextWithoutARecordTakesNoneOfTheCells()
    {
        var columns = Enumerable.Range(1, 97).Select(i => new TableColumn("c" + i, TableColumnType.Number));
        var doc = Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number), .. columns]));
        doc = Open(doc.SetScript(new("", "Title", "Crystal", "String", "If IsNull({sales.city}) Then \"No sales\" Else If {sales.city} > \"M\" Then \"Late\" Else \"Early\"")));
        doc = Select(Place(doc, "Report footer", "Title", "@Title", "Formula", 0), "{sales.amount} = 1");
        var rows = Enumerable.Range(1, 20_000).Select(i => new Dictionary<string, object> { ["sales.city"] = "Rome", ["sales.amount"] = i }).ToArray();
        foreach (int i in Enumerable.Range(1, 97)) rows[0]["sales.c" + i] = 1;
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows }));
        Assert.Equal("Late", PrintedReport.ReadPage(print.Pdf, 1).Text.Trim());
    }

    // The converter edits the text of a formula, also inside quotes: a period after a number, or the words End If.
    [Theory]
    [InlineData("String", "If {?Word} > \"M\" Then {?Word} Else \"All\"", "Phase 1. North end if 2.")]
    [InlineData("String", "If IsNull({sales.city}) Then \"No sales in \" & {?Word} Else If {sales.city} > \"M\" Then \"Late\" Else \"Early\"", "No sales in Phase 1. North end if 2.")]
    [InlineData("Number", "If IsNull({sales.city}) Then 1.5 Else If {sales.city} > \"M\" Then 1 Else 2", "1.50")]
    [InlineData("Boolean", "If IsNull({sales.city}) Then True Else {sales.city} > \"M\"", "True")]
    public async Task AComparisonKeepsItsValueWithoutARecord(string type, string text, string expected)
    {
        var doc = Select(Place(Report(("Title", type, text)), "Report footer", "Title", "@Title", "Formula", 6000), "{sales.amount} > 1000");
        var answers = new { Word = "Phase 1. North end if 2.", Limit = 2 };
        Assert.Equal(expected, await Print(doc, answers));
        Assert.Equal(expected + " 7.00", await Print(Inside(doc), answers));
    }

    [Fact]
    public async Task AnUnansweredParameterLosesNoRecord()
    {
        var doc = Report(("Letter", "String", "Mid({sales.city}, {?Limit}, 1)"), ("Part", "Number", "If {sales.city} = {?Word} Then 1 Else 2"));
        doc = Select(Place(Place(doc, "Details", "Letter", "@Letter", "Formula", 3000), "Details", "Part", "@Part", "Formula", 6000), "{@Part} = 2");
        Assert.Equal("Bergen e 2.00 Rome o 2.00 7.00", await Print(Inside(doc)));
        Assert.Equal("Bergen 2.00 Rome 2.00 7.00", await Print(Inside(doc), new { Word = "Oslo" }));
    }

    // A formula of the read pass and the selection can both read the answer. It keeps its type.
    [Theory]
    [InlineData("{@Days} > 5")]
    [InlineData("{@Day} > {?From}")]
    public async Task ASelectionByADateSharesItsFormulaWithTheReadPass(string selection)
    {
        var doc = Report(("Day", "Date", "Date(2026, 1, 1) + {sales.amount}"), ("Days", "Number", "{@Day} - {?From}"), ("Read", "Number", "WhileReadingRecords; {@Days} + 1"));
        doc = Select(Place(doc, "Details", "Read", "@Read", "Formula", 3000), selection);
        Assert.Equal("Bergen 187.00 Rome 27.00", await Print(doc));
        Assert.Equal("Bergen 187.00 Rome 27.00 7.00", await Print(Inside(doc)));
    }
}
