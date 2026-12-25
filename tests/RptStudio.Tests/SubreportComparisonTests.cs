using System.Globalization;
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

    private static readonly (string City, int Amount)[] Towns = [("Oslo", 10), ("Bergen", 200), ("Aardal", 40)];
    private static readonly object Bergen = new { Word = "Bergen", Limit = 20 };

    // A main report prints them with the formula engine, unless they read a summary. In a subreport the report engine
    // does, and it has no such functions and orders Aardal after Oslo with Norwegian settings.
    [Theory]
    [InlineData("Number", "If {sales.city} StartsWith {?Word} Then 1 Else 2", "2.00", "1.00", "2.00")]
    [InlineData("String", "If {sales.city} StartsWith {?Word} Then \"A\" Else If {sales.city} StartsWith \"Os\" Then \"B\" Else \"C\"", "B", "A", "C")]
    [InlineData("Number", "If ({sales.city}) StartsWith (LowerCase({?Word}) & \"\") Then {sales.amount} * 2 Else 0", "0.00", "400.00", "0.00")]
    [InlineData("Boolean", "{sales.city} StartsWith {?Word}", "False", "True", "False")]
    [InlineData("Number", "StrCmp({sales.city}, {?Word})", "1.00", "0.00", "-1.00")]
    [InlineData("Number", "StrCmp({sales.city}, UpperCase({?Word}))", "1.00", "1.00", "-1.00")]
    [InlineData("Number", "StrCmp({sales.city}, UpperCase({?Word}), 1)", "1.00", "0.00", "-1.00")]
    [InlineData("Number", "Sgn({sales.amount} - {?Limit})", "-1.00", "1.00", "1.00")]
    [InlineData("Number", "If {sales.city} = {?Word} Then 5 Else Sgn({sales.amount} - {?Limit} * 2)", "-1.00", "5.00", "0.00")]
    [InlineData("String", "If {sales.amount} In 10 _To_ {?Limit} * 10 Then \"in\" Else \"out\"", "out", "out", "in")]
    [InlineData("String", "If {sales.amount} In 10 _To {?Limit} * 10 Then \"in\" Else \"out\"", "out", "in", "in")]
    [InlineData("String", "If ({sales.amount}) In (10) To_ ({?Limit} * 10) Then \"in\" Else \"out\"", "in", "out", "in")]
    [InlineData("String", "If {sales.city} In \"A\" _To_ {?Word} Then \"in\" Else \"out\"", "out", "out", "in")]
    [InlineData("String", "If {sales.city} In \"A\" To {?Word} Then \"in\" Else \"out\"", "out", "in", "in")]
    [InlineData("String", "If ({sales.city}) In [\"A\" _To {?Word}, UpFrom_ \"P\"] Then \"in\" Else \"out\"", "out", "in", "in")]
    [InlineData("Number", "If {sales.city} In UpTo_ {?Word} Or {sales.amount} In UpFrom ({?Limit} * 10) Then 1 Else 2", "2.00", "1.00", "1.00")]
    [InlineData("String", "If {sales.city} > {?Word} Then \"after\" Else \"before\"", "after", "before", "before")]
    [InlineData("Number", "If UpperCase({sales.city}) >= {?Word} Then 1 - 1 Else 1 + 1", "0.00", "0.00", "2.00")]
    [InlineData("String", "If (({sales.city}) & \"\") > ({?Word}) And ({sales.amount} > 5) Then \"after\" Else \"before\"", "after", "before", "before")]
    [InlineData("Number", "Select {sales.city} Case \"A\" To \"B\": 1 Case {?Word}, \"x\": 2 Default: 3", "3.00", "2.00", "1.00")]
    [InlineData("Number", "Select {sales.city} Case Is > {?Word}: 1 Case \"A\" To \"B\": 2 Default: 3", "1.00", "3.00", "2.00")]
    [InlineData("Number", "' It's a remark\nIf {sales.city} StartsWith _\n {?Word} Then\n formula = 1\nElse\n formula = 2\nEnd If", "2.00", "1.00", "2.00")]
    [InlineData("String", "WhilePrintingRecords\nIf {sales.amount} In 10 _\r\n _To_ {?Limit} * 10 Then formula = \"in\" Else formula = \"out\"", "out", "out", "in")]
    [InlineData("Number", "Dim n As Number\nIf {sales.city} StartsWith {?Word} Then n = 1 Else n = 2\nformula = n", "2.00", "1.00", "2.00")]
    public async Task AnAnswerOfASubreportComparesAsInAMainReport(string type, string text, string oslo, string bergen, string aardal)
    {
        var doc = Open(Report().SetScript(new("", "Part", text.Contains("formula = ") ? "Basic" : "Crystal", type, text)));
        Assert.Null(FormulaEngine.CheckFormulas([doc.Layout.Formulas["Part"]], doc.Layout.Inputs?.Types)[0].Error);
        doc = Place(doc, "Details", "Part", "@Part", "Formula", 4000);
        await InEachLanguage(async () =>
        {
            Assert.Equal($"Oslo {oslo} Bergen {bergen} Aardal {aardal}", await Print(doc, Bergen, Towns));
            Assert.Equal($"Oslo {oslo} Bergen {bergen} Aardal {aardal} 7.00", await Print(Inside(doc), Bergen, Towns));
        });
    }

    [Theory]
    [InlineData("{sales.city} StartsWith {?Word}", "Bergen")]
    [InlineData("Not ({sales.city} StartsWith {?Word})", "Oslo Aardal")]
    [InlineData("{@Starts} = 1", "Bergen")]
    [InlineData("StrCmp({sales.city}, {?Word}) > 0", "Oslo")]
    [InlineData("{@Compared} < 0", "Aardal")]
    [InlineData("Sgn({sales.amount} - {?Limit}) = 1", "Bergen Aardal")]
    [InlineData("{sales.amount} In 10 _To_ {?Limit} * 10", "Aardal")]
    [InlineData("{sales.amount} In [1 To_ {?Limit}, 200]", "Oslo Bergen")]
    [InlineData("{sales.city} > {?Word}", "Oslo")]
    [InlineData("{sales.city} In \"A\" To {?Word}", "Bergen Aardal")]
    public async Task ASelectionInASubreportComparesAsInAMainReport(string selection, string expected)
    {
        var plain = Report(("Starts", "Number", "If {sales.city} StartsWith {?Word} Then 1 Else 2"), ("Compared", "Number", "StrCmp({sales.city}, {?Word})"));
        var doc = Select(plain, selection);
        string others = string.Join(" ", Towns.Select(t => t.City).Except(expected.Split(' ')));
        var hidden = new[] { ("Crystal", selection), ("Basic", $"formula = {selection.Replace("[", "Array(").Replace("]", ")")} ' it's hidden") }.Select(rule =>
            Open(plain.SetObjectFormat(new(new("", Section: Section(plain, "Details")), [new("SectionSuppress", Formula: rule.Item2, Syntax: rule.Item1)])))).ToArray();
        await InEachLanguage(async () =>
        {
            Assert.Equal(expected, await Print(doc, Bergen, Towns));
            Assert.Equal(expected + " 7.00", await Print(Inside(doc), Bergen, Towns));
            foreach (var report in hidden)
            {
                Assert.Equal(others, await Print(report, Bergen, Towns));
                Assert.Equal(others + " 7.00", await Print(Inside(report), Bergen, Towns));
            }
        });
    }

    // The formula engine applies a group selection. The report engine has its own words in the formulas that it reads.
    [Theory]
    [InlineData("Crystal", "If {sales.city} > {?Word} Then 1 Else 2")]
    [InlineData("Crystal", "If {sales.city} StartsWith \"O\" And {?Limit} > 0 Then 1 Else 2")]
    [InlineData("Crystal", "If {sales.city} In \"C\" _To_ \"Z\" And {?Limit} > 0 Then 1 Else 2")]
    [InlineData("Crystal", "If ({sales.amount} In 5 To_ {?Limit}) And {sales.city} > {?Word} Then 1 Else 2")]
    [InlineData("Basic", "If {sales.city} > {?Word} Then ' it's later\n formula = 1\nElse\n formula = 2\nEnd If")]
    [InlineData("Basic", "Dim n As Number\nn = 2\nIf {sales.city} StartsWith \"O\" And {?Limit} > 0 Then n = 1\nformula = n")]
    // Nothing answers this one, so the print takes its part out of the formula.
    [InlineData("Crystal", "If HasValue({?Tag}) And {sales.city} > {?Tag} Then 3 Else If {sales.city} > {?Word} Then 1 Else 2")]
    public async Task AGroupSelectionReadsAFormulaOfTheReportEngine(string syntax, string text)
    {
        var doc = Open(Parameter(Report(), new() { Name = "Tag", Type = "String", Optional = true }).SetScript(new("", "Part", syntax, "Number", text)));
        doc = Place(Open(doc.InsertGroup(new("", "sales.city", "Ascending", "sales.amount"))), "Details", "Part", "@Part", "Formula", 4000);
        doc = Select(doc, "Minimum({@Part}, {sales.city}) = 1", "Group selection");
        await InEachLanguage(async () =>
        {
            Assert.Equal("Oslo Oslo 1.00 10.00", await Print(doc, Bergen, Towns));
            Assert.Equal("Oslo Oslo 1.00 10.00 7.00", await Print(Inside(doc), Bergen, Towns));
        });
    }

    // An end without a value has no limit, and a null in a list ends the formula. The report engine's words for them say something else.
    [Theory]
    [InlineData("If {sales.city} = \"Oslo\" And {sales.amount} In UpTo {?Cap} Then 1 Else 2", "Minimum({@Part}, {sales.city}) = 1")]
    [InlineData("If {sales.city} <> \"Oslo\" Or {sales.amount} In [0 To_ 15, 15 To_ {sales.cap}] Then 1 Else 2", "Count({@Part}, {sales.city}) = 0")]
    public async Task AGroupSelectionReadsARangeAsTheAuthorWroteIt(string text, string selection)
    {
        var doc = Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number), new("cap", TableColumnType.Number)]));
        doc = Open(Parameter(doc, new() { Name = "Cap", Type = "Number", Optional = true }).SetScript(new("", "Part", "Crystal", "Number", text)));
        doc = Place(Open(doc.InsertGroup(new("", "sales.city", "Ascending", "sales.amount"))), "Details", "Amount", "sales.amount", null, 0);
        Assert.Equal("Oslo 10.00 10.00", await Print(Select(doc, selection, "Group selection"), new { }, Towns));
    }

    // Without a record the report engine still reads each formula, and one that it does not know stops the print.
    [Theory]
    [InlineData("If {sales.city} StartsWith \"B\" Then 1 Else 2")]
    [InlineData("If {sales.city} StartsWith {?Word} Then 1 Else 2")]
    [InlineData("If {sales.amount} In 10 _To_ 200 Then 1 Else 2")]
    [InlineData("Sgn({sales.amount}) + StrCmp({sales.city}, \"M\")")]
    public async Task ASubreportWithoutRecordsPrints(string text)
    {
        var doc = Place(Report(("Part", "Number", text)), "Details", "Part", "@Part", "Formula", 4000);
        Assert.Equal("7.00", await Print(Inside(doc), Bergen, []));
        Assert.Equal("", await Print(doc, Bergen, []));
    }

    // A main report also leaves a formula to the report engine when it reads a summary.
    [Theory]
    [InlineData("If {sales.city} StartsWith \"B\" Then Sum({sales.amount}) Else 0", "0.00", "250.00", "0.00")]
    [InlineData("If {sales.city} > \"B\" Then Sum({sales.amount}) Else Sgn(-{sales.amount})", "250.00", "250.00", "-1.00")]
    [InlineData("If {sales.amount} In 10 _To_ Sum({sales.amount}) Then 1 Else 2", "2.00", "1.00", "1.00")]
    // A text can go over two lines and have a bracket. On Windows its line break counts as two characters.
    [InlineData("If {sales.city} StartsWith 'B' Then Sum({sales.amount}) Else Sgn(Len('a (\n%b'))", "1.00", "250.00", "1.00")]
    [InlineData("If Len('a\nb') > 2 And {sales.city} StartsWith 'B' Then Sum({sales.amount}) Else 0", "0.00", "250.00", "0.00")]
    [InlineData("Select {sales.city}\n Case \"A\" To \"C\": Sum({sales.amount})\n Default: 1", "1.00", "250.00", "250.00")]
    public async Task AComparisonBesideATotalHasTheSameRule(string text, string oslo, string bergen, string aardal)
    {
        var doc = Place(Report(("Part", "Number", text)), "Details", "Part", "@Part", "Formula", 4000);
        await InEachLanguage(async () =>
        {
            Assert.Equal($"Oslo {oslo} Bergen {bergen} Aardal {aardal}", await Print(doc, Bergen, Towns));
            Assert.Equal($"Oslo {oslo} Bergen {bergen} Aardal {aardal} 7.00", await Print(Inside(doc), Bergen, Towns));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheReportEngineOrdersTextAsTheFormulaEngine(bool ignoreCase)
    {
        string[] words = ["", " ", "a", "A", "a ", "aa", "Aa", "Aardal", "Åre", "Ærø", "Bergen", "bergen", "co-op", "coop", "CO-OP", "É", "e", "Ø", "O", "Oslo ", "Oslo", "z", "ß", "ss", "10", "9", "1e2", "100", "_", "-", "\"", "日本"];
        await InEachLanguage(() =>
        {
            foreach (string left in words)
                foreach (string right in words)
                    Assert.True(Math.Sign(FormulaEngine.CompareText(left, right, ignoreCase)) ==
                        Math.Sign(PrintText.SortKey(left, ignoreCase).CompareTo(PrintText.SortKey(right, ignoreCase))), $"'{left}' and '{right}'");
            return Task.CompletedTask;
        });
    }

    // The formula engine compares the bytes of UTF-8 text.
    [Theory]
    [InlineData("\U0001F600", "\uFF21", 1)]
    [InlineData("a", "B", 1)]
    [InlineData("a ", "a", 1)]
    [InlineData("", "a", -1)]
    public void ACharacterOrderIsThatOfTheFormulaEngine(string left, string right, int expected)
    {
        Assert.Equal(expected, PrintText.StrCmp(left, right));
        var row = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["t.a"] = left, ["t.b"] = right });
        Assert.Equal(expected, FormulaEngine.Evaluate(row, new Dictionary<string, ReportFormula>(), [new("v", new("StrCmp({t.a}, {t.b})"))])["v"].Value.GetDouble());
    }

    // The work of the last rewrite doubled with each If in another one, so that this print never ended.
    [Fact]
    public async Task ManyBranchesPrintInTime()
    {
        string text = "If {sales.city} > {?Word} Then 1 " + string.Concat(Enumerable.Range(1, 40).Select(n => $"Else If {{sales.amount}} = {n} Then {n + 1} ")) + "Else 0";
        var doc = Place(Report(("Part", "Number", text)), "Details", "Part", "@Part", "Formula", 4000);
        Assert.Equal("Oslo 1.00 Bergen 0.00 Aardal 41.00 7.00", await Print(Inside(doc), Bergen, Towns).WaitAsync(TimeSpan.FromMinutes(1)));
    }

    internal static async Task InEachLanguage(Func<Task> check)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            foreach (string language in new[] { "en-US", "nb-NO" })
            {
                CultureInfo.CurrentCulture = new(language);
                await check();
            }
        }
        finally { CultureInfo.CurrentCulture = before; }
    }
}
