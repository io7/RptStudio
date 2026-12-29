using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// The report engine's converter reads Crystal syntax. The print restates a formula in Basic syntax for it.
public sealed class BasicFormulaPrintTests
{
    private static readonly Lazy<ReportDocument> Plain = new(() =>
    {
        var doc = Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number), new("note", TableColumnType.Text)]));
        return Place(Parameter(doc, new() { Name = "Limit", Type = "Number" }), "Details", "City", "sales.city", null, 0);
    });

    private static readonly (string City, int? Amount, string? Note)[] Sales = [("Oslo", 10, "x"), ("Bergen", 200, null), ("Rome", 40, "it's")];

    private static ReportDocument Write(ReportDocument doc, string name, string type, string text, string syntax = "Basic") => Open(doc.SetScript(new("", name, syntax, type, text)));

    private static ReportDocument Shown(string type, string text, string section = "Details", string syntax = "Basic", ReportDocument? doc = null) =>
        Place(Write(doc ?? Plain.Value, "F", type, text, syntax), section, "FField", "@F", "Formula", 5000);

    private static ReportDocument Inside(ReportDocument child)
    {
        var main = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
        return Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 600)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) }));
    }

    private static async Task<string> Print(ReportDocument doc, (string City, int? Amount, string? Note)[]? sales = null, string? warning = null)
    {
        var rows = (sales ?? Sales).Select(r => new Dictionary<string, object?> { ["sales.city"] = r.City, ["sales.amount"] = r.Amount, ["sales.note"] = r.Note }).ToArray();
        var answers = new { Limit = 20 };
        object data = doc.Layout.Subreports.Count == 0 ? new { rows, parameters = answers }
            : new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 7 } }, subreports = new { Lines = rows }, subreportParameters = new { Lines = answers } };
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
        if (warning == null) Assert.Empty(print.Warnings);
        else Assert.Contains(warning, Assert.Single(print.Warnings), StringComparison.Ordinal);
        return Regex.Replace(PrintedReport.ReadPage(print.Pdf, 1).Text, @"\s+", " ").Trim();
    }

    [Theory]
    // " _" joins two lines: in an assignment, before and after an operator, in a call and in an If.
    [InlineData("Number", "formula = _\n {sales.amount} + 1", "11.00", "201.00", "41.00")]
    [InlineData("Number", "formula = {sales.amount} _\n + 1", "11.00", "201.00", "41.00")]
    [InlineData("Number", "formula = {sales.amount} + _\n 1 + _  \n 2", "13.00", "203.00", "43.00")]
    [InlineData("Number", "formula = Round({sales.amount} / 4, _\n 0)", "3.00", "50.00", "10.00")]
    [InlineData("String", "If {sales.amount} > 20 _\n And {sales.amount} < 100 Then\n formula = \"mid\"\nElse\n formula = _\n \"other\"\nEnd If", "other", "other", "mid")]
    [InlineData("String", "If {sales.amount} > 20 Then _\n formula = \"big\" _\n Else formula = \"small\"", "small", "big", "big")]
    [InlineData("String", "If {sales.city} = \"oslo\" _\n Then formula = \"A\" Else formula = \"B\"", "A", "B", "B")]
    [InlineData("Number", "formula = 100 * {sales.amount} _\n / Sum({sales.amount})", "4.00", "80.00", "16.00")]
    // A quoted text and the comment before a join are no part of it. A comment goes on after a join.
    [InlineData("String", "formula = \"a_\" & \"b _\" & _\n {sales.city}", "a_b _Oslo", "a_b _Bergen", "a_b _Rome")]
    [InlineData("Number", "formula = {sales.amount} ' more _\n formula = 5\n", "10.00", "200.00", "40.00")]
    // When to evaluate, on a line of its own and before a colon.
    [InlineData("Number", "WhilePrintingRecords\nformula = {sales.amount} + 1", "11.00", "201.00", "41.00")]
    [InlineData("Number", "whileprintingrecords : formula = {sales.amount} + 1", "11.00", "201.00", "41.00")]
    [InlineData("Number", "WhileReadingRecords\nformula = {sales.amount} + 1", "11.00", "201.00", "41.00")]
    [InlineData("Number", "WhileReadingRecords : formula = {sales.amount} + 1", "11.00", "201.00", "41.00")]
    [InlineData("Number", "BeforeReadingRecords\nformula = 1 + 2", "3.00", "3.00", "3.00")]
    [InlineData("Number", "BeforeReadingRecords : formula = 1 + 2", "3.00", "3.00", "3.00")]
    [InlineData("String", "WhilePrintingRecords\nIf {sales.amount} > 20 Then\n formula = \"big\"\nElse\n formula = \"small\"\nEnd If", "small", "big", "big")]
    [InlineData("Number", "WhilePrintingRecords ' now\nformula = 100 * {sales.amount} / Sum({sales.amount})", "4.00", "80.00", "16.00")]
    [InlineData("Number", "WhilePrintingRecords\nIf {sales.amount} > 100 Then\n formula = 3\nElseIf {sales.amount} > 20 Then\n formula = 2\nElse\n formula = 1\nEnd If", "1.00", "3.00", "2.00")]
    // Comments.
    [InlineData("String", "formula = \"a\" ' remark", "a", "a", "a")]
    [InlineData("Number", "formula = {sales.amount} ' it's \"one\"", "10.00", "200.00", "40.00")]
    [InlineData("Number", "Rem a \"remark\nformula = {sales.amount} + 1\nRem {sales.nothing}", "11.00", "201.00", "41.00")]
    [InlineData("Number", "formula = {sales.amount} + 1 : Rem a remark", "11.00", "201.00", "41.00")]
    [InlineData("String", "formula = \"it's \" & {sales.city} ' isn't it", "it's Oslo", "it's Bergen", "it's Rome")]
    [InlineData("String", "formula = \"say \"\"hi\"\"\" & \" 'n Rem\" ' remark", "say \"hi\" 'n Rem", "say \"hi\" 'n Rem", "say \"hi\" 'n Rem")]
    [InlineData("String", "If {sales.amount} > 20 Then ' big ones\n formula = \"big\" ' yes\nElse ' the rest\n formula = \"small\"\nEnd If ' done", "small", "big", "big")]
    [InlineData("String", "formula = \"http://x\" & {sales.city}", "http://xOslo", "http://xBergen", "http://xRome")]
    // Statements that the converter does not follow itself.
    [InlineData("String", "formula = \"small\"\nIf {sales.amount} > 20 Then formula = \"big\"", "small", "big", "big")]
    [InlineData("String", "If {sales.amount} > 20 Then\n If {sales.amount} > 100 Then\n  formula = \"huge\"\n Else\n  formula = \"big\"\n End If\nElse\n formula = \"small\"\nEnd If", "small", "huge", "big")]
    [InlineData("Number", "If {sales.amount} > 20 Then formula = 1 : formula = formula + 1 Else formula = 5", "5.00", "2.00", "2.00")]
    [InlineData("Number", "If {sales.amount} > 20 Then\nElse\n formula = 4\nEnd If", "4.00", "0.00", "0.00")]
    [InlineData("Number", "If {sales.amount} > 20 Then If {sales.amount} > 100 Then formula = 3 Else formula = 2", "0.00", "3.00", "2.00")]
    [InlineData("Number", "Select Case Sum({sales.amount})\nCase Is > 1000, 7\n formula = 1\nCase 100 To 300\n formula = 2\nCase Else\n formula = 3\nEnd Select", "2.00", "2.00", "2.00")]
    [InlineData("Number", "WhilePrintingRecords\nSelect Case {sales.city}\nCase \"Oslo\", \"Rome\"\n formula = 1\nCase Else\n formula = 2\nEnd Select", "1.00", "2.00", "1.00")]
    [InlineData("String", "WhilePrintingRecords\nformula = Array(\"a\", \"b\", \"c\")(2) & {sales.city}(1 To 2)", "bOs", "bBe", "bRo")]
    // Variables.
    [InlineData("String", "Dim s As String ' a text\ns = {sales.city} & _\n \"!\"\nIf {sales.amount} > 20 Then s = s & \"b\"\nformula = s", "Oslo!", "Bergen!b", "Rome!b")]
    [InlineData("Number", "Dim x As Number : x = 3 : formula = x + 1", "4.00", "4.00", "4.00")]
    [InlineData("Number", "If {sales.city} In Array(\"Oslo\", \"Rome\") Then formula = 100 * {sales.amount} / Sum({sales.amount}) Else formula = 1", "4.00", "1.00", "16.00")]
    [InlineData("Number", "If {sales.amount} In Array(10, 200) Then formula = {sales.amount} \\ 5 Else formula = 2.4", "2.00", "40.00", "2.40")]
    [InlineData("Number", "WhilePrintingRecords ' counts\nShared n As Number\nn = n + _\n 1\nformula = n", "1.00", "2.00", "3.00")]
    public async Task AFormulaPrintsItsValue(string type, string text, string oslo, string bergen, string rome)
    {
        string expected = $"Oslo {oslo} Bergen {bergen} Rome {rome}";
        foreach (string written in new[] { text, text.Replace("\n", "\r\n") })
        {
            Assert.Null(FormulaEngine.CheckFormulas([new(written, true)], Plain.Value.Layout.Inputs?.Types)[0].Error);
            Assert.Equal(expected, await Print(Shown(type, written)));
        }
        Assert.Equal(expected, await Print(Inside(Shown(type, text))));
    }

    [Theory, Culture("en-US")]
    [InlineData("11", "2", "2.00", "-2.00", 1.5)]
    [InlineData("12", "1", "20.0", "-20.0", 15)]
    [InlineData("13", "0", "1200", "-1200", 1234.567)]
    public async Task AStoredRoundingStepAppliesBeforeDecimals(string step, string places, string positive, string negative, double amount)
    {
        var doc = Place(Plain.Value, "Details", "Value", "sales.amount", null, 5000);
        var field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Value");
        doc = Open(doc.SetObjectFormat(new(new("", field.FormatIndex!.Value),
            [new("SystemDefaults", "false"), new("DecimalPlaces", places), new("Rounding", step)])));
        var rows = new[] { new { amount = amount, city = "First" }, new { amount = -amount, city = "Last" } };
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows, parameters = new { Limit = 20 } }));
        Assert.Empty(print.Warnings);
        string output = Regex.Replace(PrintedReport.ReadPage(print.Pdf, 1).Text, @"\s+", " ").Trim();
        Assert.Equal($"First {positive} Last {negative}", output.Replace(",", "", StringComparison.Ordinal));

        int band = Section(doc, "Details");
        int index = doc.Layout.Sections[band].Objects.ToList().FindIndex(o => o.Name == "Value");
        var row = JsonSerializer.Serialize(new Dictionary<string, double> { ["sales.amount"] = amount });
        var preview = doc.PreviewRow("", row).Sections[band].Objects[index];
        Assert.Equal(positive, preview.Text?.Replace(",", "", StringComparison.Ordinal));
    }

    [Fact, Culture("en-US")]
    public async Task ANewCurrencyFormulaStartsWithTheDefaultSymbol()
    {
        var report = Shown("Currency", "CCur({sales.amount})", syntax: "Crystal");
        Assert.Equal("Oslo $10.00 Bergen $200.00 Rome $40.00", await Print(report));
        var field = report.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "FField");
        var saved = Open(report.SetObjectFormat(new(new("", field.FormatIndex!.Value),
            [new("SystemDefaults", "false"), new("CurrencySymbol", "Rs")])));
        Assert.Equal("Oslo Rs10.00 Bergen Rs200.00 Rome Rs40.00", await Print(saved));
    }

    // Both syntaxes give the default of the type for an If without an Else.
    [Theory]
    [InlineData("Number", "7", "0.00", "7.00")]
    [InlineData("Boolean", "True", "False", "True")]
    [InlineData("String", "\"x\"", "", "x")]
    [InlineData("Number", "Sum({sales.amount})", "0.00", "250.00")]
    [InlineData("Currency", "CCur(5)", "$0.00", "$5.00")]
    public async Task AnIfWithoutAnElseHasTheDefaultOfItsType(string type, string value, string without, string with)
    {
        string expected = $"Oslo {without} Bergen {with} Rome {with}".Replace("  ", " ");
        Assert.Equal(expected, await Print(Shown(type, $"If {{sales.amount}} > 20 Then\n formula = {value}\nEnd If")));
        Assert.Equal(expected, await Print(Shown(type, $"If {{sales.amount}} > 20 Then {value}", syntax: "Crystal")));
    }

    // A part can be a number, and no part at all is an empty text. A sum keeps the fraction of each part.
    [Culture("en-US")]
    [Theory]
    [InlineData("String", "formula = {sales.city}\nIf {sales.amount} > 20 Then formula = formula & ({sales.amount} + 0.25)", "Oslo", "Bergen200.25", "Rome40.25")]
    [InlineData("String", "formula = {sales.city}\nIf {sales.amount} > 20 Then\n If {sales.amount} > 100 Then formula = formula & 5.25\nElse\n formula = formula & \"-\" & ({sales.amount} + 0.25)\nEnd If", "Oslo-10.25", "Bergen5.25", "Rome")]
    [InlineData("String", "formula = {sales.city}\nIf Sum({sales.amount}) > 20 Then formula = formula & (Count({sales.amount}) + 0.25)", "Oslo3.25", "Bergen3.25", "Rome3.25")]
    [InlineData("String", "formula = {sales.city}\nIf {sales.amount} > 20 Then formula = formula + \"!\" + {sales.city}", "Oslo", "Bergen!Bergen", "Rome!Rome")]
    [InlineData("String", "formula = {sales.city}\nformula = formula + Chr(65) + Chr(66)", "OsloAB", "BergenAB", "RomeAB")]
    [InlineData("String", "formula = {sales.city}\nIf {sales.amount} > 20 Then formula = formula + Chr(65) + Chr(66) + CStr(1 + 2, 0)", "Oslo", "BergenAB3", "RomeAB3")]
    [InlineData("Number", "formula = {sales.amount}\nIf {sales.amount} > 20 Then\n If {sales.amount} > 100 Then formula = formula + 1\nElse\n formula = formula + {sales.amount} / 4\nEnd If", "12.50", "201.00", "40.00")]
    // The report engine gives an If the type of its first value, and a whole number has no place for a fraction.
    [InlineData("Number", "formula = 0\nIf {sales.amount} > 100 Then\n formula = formula + 10\nElseIf {sales.amount} > 20 Then\n formula = formula + 7.5\nEnd If", "0.00", "10.00", "7.50")]
    [InlineData("Number", "formula = 10\nIf {sales.amount} > 20 Then formula = formula + 2 Else formula = formula + {sales.amount} / 4", "12.50", "12.00", "12.00")]
    [InlineData("Number", "formula = Count({sales.amount})\nIf {sales.amount} > 20 Then formula = formula * 2 Else formula = formula / 2", "1.50", "6.00", "6.00")]
    [InlineData("Number", "If {sales.amount} > 20 Then\n If {sales.amount} > 100 Then formula = Len({sales.city}) Else formula = 3\nElse\n formula = 0.5\nEnd If", "0.50", "6.00", "3.00")]
    [InlineData("Number", "formula = {sales.amount}\nIf {sales.amount} > 20 Then\n If {sales.amount} > 100 Then formula = formula + 5.0\nElse\n formula = formula + 7.5\nEnd If", "17.50", "205.00", "40.00")]
    [InlineData("Number", "formula = {sales.amount}\nIf {sales.amount} > 20 Then formula = formula + 7 \\ 2 Else formula = formula + 7.5", "17.50", "203.00", "43.00")]
    [InlineData("Number", "formula = 1\nIf {sales.amount} > 20 Then\n If {sales.amount} > 100 Then formula = 7 \\ 2 Else formula = Weekday(CDate(2026, 12, 25))\nElse\n formula = 2.5\nEnd If", "2.50", "3.00", "6.00")]
    [InlineData("Number", "formula = 2\nIf Sum({sales.amount}) > 1000 Then\n formula = Count({sales.amount})\nElse\n formula = 1.25\nEnd If", "1.25", "1.25", "1.25")]
    [InlineData("Number", "formula = 2\nIf {sales.amount} > 100 Then\n formula = {sales.amount} \\ 12\nElseIf {sales.amount} > 20 Then\n formula = 7.5\nElse\n formula = 0.25\nEnd If", "0.25", "16.00", "7.50")]
    [InlineData("Number", "formula = 2\nIf {sales.amount} > 100 Then\n formula = IIf({sales.city} = \"Oslo\", 1, 2) + 3\nElse\n formula = 0.5\nEnd If", "0.50", "5.00", "0.50")]
    [InlineData("Number", "If {sales.amount} > 20 Then\n If {sales.amount} > 100 Then formula = 1 Else formula = 2\nElse\n formula = 2.4\nEnd If", "2.40", "1.00", "2.00")]
    [InlineData("Number", "formula = 0\nIf {sales.amount} > 100 Then formula = formula + IIf({sales.city} = \"Oslo\", 1, 2) Else formula = formula + 0.5\nformula = formula + Len(\"x\")", "1.50", "3.00", "1.50")]
    [InlineData("Number", "formula = 2\nIf {sales.amount} > 100 Then formula = formula + 1\nIf {sales.amount} < 40 Then formula = 0.25", "0.25", "3.00", "2.00")]
    [InlineData("Number", "formula = 0.25\nIf {sales.amount} >= 40 Then\n formula = 2\n If {sales.amount} > 100 Then formula = formula + 1\nEnd If", "0.25", "3.00", "2.00")]
    [InlineData("Number", "formula = 2\nIf {sales.amount} > 100 Then formula = Len({sales.city}) Else formula = Len(\"x\") / Len({sales.city})", "0.25", "6.00", "0.25")]
    [InlineData("Number", "formula = 2\nIf {sales.amount} > 100 Then formula = Len(\"abcdef\") Else formula = IIf({sales.amount} > 20, 1, {sales.amount} / 4)", "2.50", "6.00", "1.00")]
    [InlineData("Number", "formula = 2\nIf {sales.amount} > 100 Then formula = Len(\"abcdef\") Else formula = Choose(2, 1, 2.4) * 2", "4.80", "6.00", "4.80")]
    [InlineData("Number", "formula = 2\nIf {sales.amount} > 100 Then formula = Len(\"abcdef\") Else formula = Len(\"abcd\") * 1000000000", "4,000,000,000.00", "6.00", "4,000,000,000.00")]
    [InlineData("Number", "formula = Len(\"ab\")\nIf formula < 2.4 Then formula = formula + 0.25 Else formula = 5", "2.25", "2.25", "2.25")]
    [InlineData("Number", "If formula < 0.4 Then formula = {sales.amount} / 4\nIf formula > 9.6 And formula < 10.4 Then formula = 1", "2.50", "50.00", "1.00")]
    [InlineData("Number", "Select Case {sales.city}\n Case \"Oslo\"\n  formula = Len({sales.city})\n Case \"Bergen\"\n  formula = 1.0 + 1\n Case Else\n  formula = 2.4\nEnd Select", "4.00", "2.00", "2.40")]
    [InlineData("Number", "formula = formula + Count({sales.amount})\nIf {sales.amount} > 20 Then formula = formula + 0.5", "3.00", "3.50", "3.50")]
    [InlineData("Number", "formula = 2\nIf {sales.amount} > 20 Then formula = formula + 0.5 - 1.25 Else formula = formula + Count({sales.amount})", "5.00", "1.25", "1.25")]
    [InlineData("Number", "formula = 2\nIf {sales.amount} > 100 Then\n formula = formula + Count({sales.amount})\nElseIf {sales.amount} > 20 Then\n formula = formula + 7.5\nEnd If", "2.00", "5.00", "9.50")]
    public async Task AStepAddsToTheValue(string type, string text, string oslo, string bergen, string rome)
    {
        var doc = Shown(type, text);
        foreach (var report in new[] { doc, Inside(doc) }) Assert.Equal($"Oslo {oslo} Bergen {bergen} Rome {rome}", await Print(report));
        // A number in a text follows the language.
        if (type == "Number") await SubreportComparisonTests.InEachLanguage(async () => Assert.Equal($"Oslo {oslo} Bergen {bergen} Rome {rome}", await Print(doc)));
    }

    // A group without an amount has no maximum. It is no zero in either branch.
    [Theory]
    [InlineData("If {?Limit} = 20 Then formula = Maximum({sales.amount}, {sales.city}) Else formula = Count({sales.amount}, {sales.city})")]
    [InlineData("If {?Limit} <> 20 Then formula = Count({sales.amount}, {sales.city}) Else formula = Maximum({sales.amount}, {sales.city})")]
    [InlineData("If {?Limit} = 5 Then\n formula = 7 \\ 2\nElseIf {?Limit} = 20 Then\n formula = Maximum({sales.amount}, {sales.city})\nElse\n formula = 0.5\nEnd If")]
    public async Task ATotalOfNothingIsEmptyInABranch(string text)
    {
        var doc = Shown("Number", text, doc: Open(Plain.Value.InsertGroup(new("", "sales.city", "Ascending", null))));
        foreach (var report in new[] { doc, Inside(doc) }) Assert.Equal("Bergen Bergen Oslo Oslo 10.00", await Print(report, [("Oslo", 10, "x"), ("Bergen", null, "x")]));
    }

    // A value and its type agree, because the report engine compares with them: 2 is more than 1.5, and it is not 2.4.
    [Culture("en-US")]
    [Theory]
    [InlineData("If {sales.amount} > 100 Then\n formula = {sales.amount} / 100\nElseIf {sales.amount} > 20 Then\n formula = 2\nElse\n formula = 1\nEnd If")]
    [InlineData("If {sales.amount} > 100 Then\n formula = {sales.amount} / 100\nElse\n If {sales.amount} > 20 Then formula = Len(\"ab\") Else formula = 0.5 + 0.5\nEnd If")]
    [InlineData("If {sales.amount} > 100 Then\n formula = 2.4\nElseIf {sales.amount} > 20 Then\n formula = {sales.amount} \\ 20\nElse\n formula = 1\nEnd If")]
    [InlineData("formula = 2.4\nIf {sales.amount} < 100 Then formula = ({sales.amount} + 20) \\ 30")]
    [InlineData("formula = 1\nIf {sales.amount} > 100 Then formula = 2.4\nIf {sales.amount} < 20 Then formula = 1 + 0\nIf {sales.amount} = 40 Then formula = Len(\"ab\")")]
    [InlineData("formula = 1\nIf {sales.amount} > 100 Then\n formula = formula + 1.4\nElseIf {sales.amount} > 20 Then\n formula = formula + Len(\"a\")\nEnd If")]
    [InlineData("If {sales.amount} < 100 Then ' small\n formula = 1 + {sales.amount} \\ 40\nElse\n formula = 2.4\nEnd If")]
    [InlineData("If {sales.amount} < 100 Then formula = 1 + {sales.amount} \\ 40 Else formula = _\n 2.4")]
    [InlineData("If {sales.amount} < 100 Then formula = formula + 1 + {sales.amount} \\ 40 Else formula = 2.4")]
    public async Task ASelectionAndAGroupCompareTheValue(string text)
    {
        (string, int?, string?)[] sales = [("Oslo", 10, "x"), ("Bergen", 240, "x"), ("Rome", 40, "x")];
        var doc = Shown("Number", text);
        Assert.Equal("Bergen 2.40 Rome 2.00", await Print(Select(doc, "{@F} > 1.5"), sales));
        Assert.Equal("Oslo 1.00 Rome 2.00", await Print(Select(doc, "{@F} < 2.4"), sales));
        Assert.Equal("Oslo 1.00", await Print(Select(doc, "{@F} < 1.4"), sales));
        // The editor offers a number group for a formula of numbers. Its text can change afterwards.
        doc = Open(Write(Plain.Value, "F", "Number", "{sales.amount}", "Crystal").InsertGroup(new("", "@F", "Ascending", "sales.amount")));
        doc = Open(doc.SetScript(new("", "F", "Basic", "Number", text) { Ordinal = doc.Layout.Scripts.Single(s => s.Name == "F").Ordinal }));
        Assert.Equal("1 Oslo 10.00 2 Rome 40.00 2.4 Bergen 240.00", await Print(doc, sales));
    }

    // An If that the converter reads itself has the type that it had, and a function such as Chr needs a whole number. In other
    // formulas a null is no number.
    [Fact]
    public async Task AWholeNumberKeepsItsType()
    {
        var doc = Write(Plain.Value, "F", "Number", "If {sales.amount} > 20 Then formula = Len({sales.city}) Else formula = Len(\"abc\")");
        doc = Place(Write(doc, "G", "String", "formula = Chr(64 + {@F})"), "Details", "GField", "@G", "Formula", 5000);
        foreach (var report in new[] { doc, Inside(doc) }) Assert.Equal("Oslo C Bergen F Rome D", await Print(report));
        string mixed = "If {sales.amount} > 20 Then formula = Len(\"abcdef\") Else formula = Int({sales.amount} / 2)";
        doc = Open(doc.SetScript(new("", "F", "Basic", "Number", mixed) { Ordinal = doc.Layout.Scripts.Single(s => s.Name == "F").Ordinal }));
        foreach (var report in new[] { doc, Inside(doc) }) Assert.Equal("Oslo E Bergen F Rome F", await Print(report));

        doc = Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Integer), new("note", TableColumnType.Text)]));
        doc = Place(Parameter(doc, new() { Name = "Limit", Type = "Number" }), "Details", "City", "sales.city", null, 0);
        (string, int?, string?)[] sales = [("Oslo", 10, "x"), ("Bergen", null, "x"), ("Rome", 3, "y")];
        foreach (string text in new[] { "formula = 0\nIf {sales.note} = \"x\" Then formula = ({sales.amount}) Else formula = 2.4", "formula = 2.4\nIf {sales.note} = \"x\" Then formula = {sales.amount}" })
        {
            var shown = Shown("Number", text, doc: doc);
            foreach (var report in new[] { shown, Inside(shown) }) Assert.Equal("Oslo 10.00 Bergen Rome 2.40", await Print(report, sales));
            foreach (string selection in new[] { "{@F} < 2.5 And {@F} > 2.3", "{@F} < 2.5" }) Assert.Equal("Rome 2.40", await Print(Select(shown, selection), sales));
        }
    }

    // The report engine finds these functions only with a whole number.
    [Fact]
    public async Task AFractionCanBeAWholeArgument()
    {
        var rounds = Write(Plain.Value, "F", "Number", "If {sales.amount} > 20 Then\n formula = 1\nElse\n formula = 0\nEnd If ' ignores case");
        rounds = Place(Write(rounds, "G", "String", "CStr(InStr(\"abcABC\", \"C\", {@F}), 0) + \" \" + CStr(Round(234.5678, {@F} - 2), 0)", "Crystal"), "Details", "GField", "@G", "Formula", 5000);
        foreach (var report in new[] { rounds, Inside(rounds) }) Assert.Equal("Oslo 6 200 Bergen 3 230 Rome 3 230", await Print(report));
        // Neither the restated formula nor the whole number loses the selection for the report engine.
        Assert.Equal("Bergen 3 230 Rome 3 230", await Print(Inside(Select(rounds, "Round({sales.amount}, {@F}) > {?Limit}"))));
        Assert.Equal("Oslo 6 200", await Print(Select(rounds, "Round({sales.amount}, {@F}) > 5 And NumericText({sales.note})"), [("Oslo", 10, "42"), ("Bergen", 200, "x")]));
        // A main report is rewritten twice.
        string once = PrintTimeFunctions.Expression("=InStrRev(\"a, a\", \"a\", Fields!F.Value, 0) & Chr(InStr(\"b\", \"b\", Fields!F.Value)) & Space(Fields!F.Value)");
        Assert.Equal("=InStrRev(\"a, a\", \"a\", RptStudio.Printing.PrintText.Whole(Fields!F.Value), 0) & Chr(RptStudio.Printing.PrintText.Whole(RptStudio.Printing.PrintText.InStr(\"b\", \"b\", Fields!F.Value))) & Space(RptStudio.Printing.PrintText.Whole(Fields!F.Value))", once);
        Assert.Equal(once, PrintTimeFunctions.Expression(once));
        var tab = Shown("Number", "formula = InStr({sales.city}, \"|\")\nIf formula = 0 Then formula = InStr(1, {sales.city}, Chr(114))");
        foreach (var report in new[] { tab, Inside(tab) }) Assert.Equal("Oslo 0.00 Bergen 3.00 Rome 0.00", await Print(report));
        // A null ends the formula there.
        (string, int?, string?)[] sales = [("Oslo", 1, null), ("Bergen", null, "erg"), ("Rome", 2, "me")];
        Assert.Equal("Bergen Rome", await Print(Select(Plain.Value, "InStr(1, {sales.city}, {sales.note}) > 0"), sales));
        Assert.Equal("Oslo Rome", await Print(Select(Plain.Value, "Round(12.5, {sales.amount}) > 5"), sales));
        // The formula engine applies a selection with a fraction there. It cuts the decimals off.
        sales = [("Oslo", 123, "x"), ("Bergen", 180, "x"), ("Rome", 200, "x")];
        Assert.Equal("Oslo Bergen", await Print(Select(Plain.Value, "Len(Space({sales.amount} / 100)) = 1"), sales));
        Assert.Equal("Oslo", await Print(Select(Plain.Value, "Round({sales.amount}, {sales.amount} / -123) = 120"), sales));
        var doc = Write(Plain.Value, "F", "Number", "If {sales.amount} > 20 Then\n formula = 2\nElse\n formula = 1\nEnd If\nIf {sales.amount} > 100 Then formula = formula + 1");
        var start = Place(Write(doc, "G", "Number", "If Sum({sales.amount}) > 0 Then InStr({@F}, {sales.city}, \"o\") Else 0", "Crystal"), "Details", "GField", "@G", "Formula", 5000);
        foreach (var report in new[] { start, Inside(start) }) Assert.Equal("Oslo 4.00 Bergen 0.00 Rome 2.00", await Print(report));
        doc = Place(Write(doc, "G", "String", "CStr(Round(2.34567, {@F}), 5) + Space({@F}) + Chr(64 + {@F}) + WeekdayName({@F})", "Crystal"), "Details", "GField", "@G", "Formula", 5000);
        foreach (var report in new[] { doc, Inside(doc) }) Assert.Equal($"Oslo {2.3:F5} ASunday Bergen {2.346:F5} CTuesday Rome {2.35:F5} BMonday", await Print(report));
    }

    // The formula engine has no NumericText. The report engine then applies the selection.
    [Fact]
    public async Task ASelectionCanCallWhatOnlyTheReportEngineHas()
    {
        (string, int?, string?)[] sales = [("Oslo", 10, "42"), ("Bergen", 200, "x"), ("Rome", 40, "7")];
        foreach (string text in new[] { "Dim n As Number\nn = {sales.amount}\nformula = n", "If {sales.amount} > 0 Then\n If {sales.city} > \"A\" Then formula = {sales.amount}\nEnd If" })
            Assert.Equal("Oslo 10.00 Rome 40.00", await Print(Select(Shown("Number", text), "{@F} > 0 And NumericText({sales.note})"), sales));
        // No answer lets every record through, also where the parameter is in a formula.
        var open = Select(Write(Plain.Value, "F", "Number", "Dim n As Number : n = {?Limit} : formula = n"), "{sales.amount} <= {@F}");
        var rows = sales.Select(r => new Dictionary<string, object?> { ["sales.city"] = r.Item1, ["sales.amount"] = r.Item2, ["sales.note"] = r.Item3 }).ToArray();
        var print = await PrintedReport.RenderAsync(open.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows }));
        Assert.Equal("Oslo Bergen Rome", Regex.Replace(PrintedReport.ReadPage(print.Pdf, 1).Text, @"\s+", " ").Trim());
        Assert.Contains("'Limit'", Assert.Single(print.Warnings));
    }

    // The last statement reads the null also where an If gave another value before it.
    [Fact]
    public async Task AnotherFormulaKnowsTheNullOfTheLastStatement()
    {
        (string, int?, string?)[] sales = [("Oslo", 10, "x"), ("Bergen", null, null), ("Rome", 40, "xy")];
        foreach (string last in new[] { "Len({sales.note})", "{sales.amount} / 10" })
        {
            var doc = Write(Plain.Value, "F", "Number", "formula = 0\nIf {sales.city} = \"Oslo\" Then formula = 1\nformula = " + last);
            doc = Place(Write(doc, "G", "String", "If {@F} > 1 Then \"big\" Else \"small\"", "Crystal"), "Details", "GField", "@G", "Formula", 5000);
            foreach (var report in new[] { doc, Inside(doc) }) Assert.Equal("Oslo small Bergen Rome big", await Print(report, sales));
            Assert.Equal("Bergen", await Print(Select(doc, "IsNull({@F})"), sales));
        }
        var asked = Shown("Number", "formula = 0\nIf {sales.city} = \"Oslo\" Then formula = 1\nformula = IIf(IsNull({sales.amount}), 0, {sales.amount})");
        foreach (var report in new[] { asked, Inside(asked) }) Assert.Equal("Oslo 10.00 Bergen 0.00 Rome 40.00", await Print(report, sales));
        asked = Shown("Number", "formula = 10\nIf {sales.city} <> \"x\" Then formula = formula + IIf((Not (IsNull({sales.amount}))), {sales.amount}, 0)");
        foreach (var report in new[] { asked, Inside(asked) }) Assert.Equal("Oslo 20.00 Bergen 10.00 Rome 50.00", await Print(report, sales));
        asked = Shown("Number", "formula = 0\nIf {sales.city} = \"Bergen\" Then formula = IIf(IsNull({sales.amount}), 0, 1) * {sales.amount}");
        foreach (var report in new[] { asked, Inside(asked) }) Assert.Equal("Oslo 0.00 Bergen Rome 0.00", await Print(report, sales));
    }

    // The converter has no expression for the shared variable. The print pass gives the value on the finished page.
    [Theory]
    [InlineData("formula = {sales.amount}\nIf {@Large} Then formula = formula * 0.5", "10.00", "200.00", "40.00")]
    [InlineData("formula = {sales.amount}\nIf {@Large} Then formula = formula + 1.5 Else formula = formula + 0.5", "10.50", "200.50", "40.50")]
    public async Task AStepCanAskASharedVariable(string text, string oslo, string bergen, string rome)
    {
        var doc = Shown("Number", text, doc: Write(Plain.Value, "Large", "Boolean", "WhilePrintingRecords; Shared BooleanVar large; large", "Crystal"));
        foreach (var report in new[] { doc, Inside(doc) }) Assert.Equal($"Oslo {oslo} Bergen {bergen} Rome {rome}", await Print(report));
    }

    // An address of many parts, a score, and a text that grows at its start. Each If that repeats the value so far doubles the expression.
    [Fact]
    public async Task ManyStepsThatAddToTheValueStillPrint()
    {
        string Steps(string step) => string.Join("\n", Enumerable.Range(1, 16).Select(i => $"If {{sales.amount}} > {i * 10} Then {step.Replace("#", (i % 10).ToString())}"));
        var after = Shown("String", "formula = {sales.city}\n" + Steps("formula = formula & \"#\""));
        var before = Shown("String", "formula = {sales.city}\n" + Steps("formula = \"#\" & formula"));
        foreach (var doc in new[] { after, Inside(after) }) Assert.Equal("Oslo Oslo Bergen Bergen1234567890123456 Rome Rome123", await Print(doc));
        foreach (var doc in new[] { before, Inside(before) }) Assert.Equal("Oslo Oslo Bergen 6543210987654321Bergen Rome 321Rome", await Print(doc));
        Assert.Equal("", await Print(before, []));
        var score = Shown("Number", "formula = Sum({sales.amount})\n" + Steps("formula = formula + # * 2 Else formula = formula + 1"));
        foreach (var doc in new[] { score, Inside(score) }) Assert.Equal("Oslo 266.00 Bergen 382.00 Rome 275.00", await Print(doc));
        string points = string.Join("\n", Enumerable.Range(1, 140).Select(i => $"If {{sales.amount}} > {i} Then formula = formula + 1"));
        Assert.Equal("Oslo 259.00 Bergen 390.00 Rome 289.00", await Print(Shown("Number", "formula = Sum({sales.amount})\n" + points)));
        var best = Open(Shown("Number", "formula = 0\n" + points).InsertGroup(new("", "sales.city", "Ascending", null)));
        Assert.Equal("Bergen Bergen 140.00", await Print(Select(best, "Maximum({@F}, {sales.city}) > 100", "Group selection")));
        string lines = string.Join("\n", Enumerable.Repeat("If formula > 0 Then formula = 2 * 1 Else formula = 0.25", 11));
        Assert.Equal("Oslo 2.00 Bergen 2.00 Rome 2.00", await Print(Shown("Number", "formula = Sum({sales.amount})\n" + lines)));
        Assert.Equal("Oslo 252.00 Bergen 268.00 Rome 255.00", await Print(Shown("Number", "formula = Sum({sales.amount})\n" + Steps("formula = formula + 1") + "\nformula = formula + Len(\"xx\")")));
        var names = Shown("String", "formula = CStr(Sum({sales.amount}), 0)\n" + Steps("formula = formula + {sales.note}"));
        Assert.Equal("Oslo 241 Bergen 241xxxxxxxxxxxxxxxx Rome 241xxx", await Print(names, [("Oslo", 1, "x"), ("Bergen", 200, "x"), ("Rome", 40, "x")]));
        // The formula engine calculates one that also reads a total.
        var total = Shown("String", "formula = CStr(Sum({sales.amount}), 0)\n" + Steps("formula = \"#\" & formula"));
        foreach (var doc in new[] { total, Inside(total) }) Assert.Equal("Oslo 250 Bergen 6543210987654321250 Rome 321250", await Print(doc));
        // The converter would read the first If of this one alone.
        var first = Shown("Number", "If {sales.amount} > 0 Then\n formula = {sales.amount}\nElse\n formula = 0\nEnd If\n" + Steps("formula = formula * 2") + "\nformula = formula + Sum({sales.amount})");
        Assert.Equal("Oslo 260.00 Bergen 13,107,450.00 Rome 570.00", await Print(first));
        // It has no selection formula beside a total. A warning names the formula.
        var lost = Shown("String", "formula = CStr(Sum({sales.amount}), 0) & RecordSelection\n" + Steps("formula = \"#\" & formula"));
        Assert.Equal("Oslo Bergen Rome", await Print(lost, warning: "@F: print preview cannot read this formula in Basic syntax. Its field is empty."));
    }

    // A group selection has the same values as the print, also where Formula has none of its own.
    [Theory]
    [InlineData("If {sales.amount} > 20 Then formula = {@G}", "Count({@F}, {sales.city}) > 0", "Bergen Bergen 201.00 Oslo Oslo 0.00 Rome Rome 41.00")]
    [InlineData("If {sales.amount} > 20 Then formula = 5\nformula = formula + 1", "Sum({@F}, {sales.city}) < 6", "Oslo Oslo 1.00")]
    [InlineData("If {sales.amount} > 20 Then formula = 0.5 Else formula = Len({sales.city})", "Sum({@F}, {sales.city}) = 0.5", "Bergen Bergen 0.50 Rome Rome 0.50")]
    public async Task AGroupSelectionReadsABasicFormula(string text, string selection, string expected)
    {
        var doc = Shown("Number", text, doc: Write(Plain.Value, "G", "Number", "formula = {sales.amount} + 1"));
        doc = Open(doc.InsertGroup(new("", "sales.city", "Ascending", null)));
        Assert.Equal(expected, await Print(Select(doc, selection, "Group selection")));
    }

    // The type of the script decides, because the text of the other formula does not show it here.
    [Theory]
    [InlineData("Number", "{sales.amount} + 1", "0.00", "201.00", "41.00")]
    [InlineData("Boolean", "{sales.amount} > 100", "False", "True", "False")]
    [InlineData("String", "{sales.city}", "", "Bergen", "Rome")]
    public async Task AnotherFormulaInAnIfWithoutAnElseLeavesTheDefault(string type, string other, string oslo, string bergen, string rome)
    {
        var doc = Write(Plain.Value, "G", type, "formula = " + other);
        foreach (string time in new[] { "", "WhilePrintingRecords\n" })
        {
            var report = Shown(type, time + "If {sales.amount} > 20 Then formula = {@G}", doc: doc);
            Assert.Equal($"Oslo {oslo} Bergen {bergen} Rome {rome}".Replace("  ", " "), await Print(report));
            Assert.Equal($"Oslo {oslo} Bergen {bergen} Rome {rome}".Replace("  ", " "), await Print(Inside(report)));
        }
    }

    [Theory]
    [InlineData("If IsNull({sales.note}) Then\n formula = \"none\"\nElse\n formula = {sales.note}\nEnd If", "x", "none", "it's")]
    [InlineData("WhilePrintingRecords\nIf IsNull({sales.note}) Then formula = \"none\" Else formula = {sales.note}", "x", "none", "it's")]
    [InlineData("formula = \"none\" ' at first\nIf Not IsNull({sales.note}) Then formula = {sales.note}", "x", "none", "it's")]
    // The first line meets the null, and that ends the formula.
    [InlineData("formula = {sales.note}\nIf IsNull({sales.note}) Then formula = \"none\"", "x", "", "it's")]
    [InlineData("formula = {sales.note}\nformula = \"all\"", "all", "", "all")]
    // A null is an empty text in the first comparison, so the formula goes on.
    [InlineData("If {sales.note} = \"\" Or IsNull({sales.note}) Then\n formula = \"none\"\nElse\n formula = {sales.note}\nEnd If\nformula = formula & \"!\"", "x!", "none!", "it's!")]
    public async Task ANullEndsTheFormulaThatReadsIt(string text, string oslo, string bergen, string rome) =>
        Assert.Equal($"Oslo {oslo} Bergen {bergen} Rome {rome}".Replace("  ", " "), await Print(Shown("String", text)));

    // The report engine calculates with a null in a branch: -79,228,162,514,264,337,593,543,950,335 printed.
    [Theory]
    [InlineData("If {sales.city} > \"A\" Then formula = -{sales.amount} Else formula = Sum({sales.amount})", "-10.00", "-200.00")]
    [InlineData("WhilePrintingRecords\nIf IsNull({sales.note}) Then\n formula = 1\nElse\n formula = {sales.amount} + 1\nEnd If", "11.00", "1.00")]
    [InlineData("WhilePrintingRecords\nformula = 1\nIf {sales.city} > \"A\" Then formula = {sales.amount} + 1", "11.00", "201.00")]
    [InlineData("WhilePrintingRecords\nIf {sales.city} > \"A\" Then formula = IIf({sales.city} > \"B\" And {sales.city} < \"S\", {sales.amount} + 1, 0) Else formula = 0", "11.00", "201.00")]
    public async Task ANullAmountInABranchPrintsNoNumber(string text, string oslo, string bergen) =>
        Assert.Equal($"Oslo {oslo} Bergen {bergen} Rome", await Print(Shown("Number", text), [("Oslo", 10, "x"), ("Bergen", 200, null), ("Rome", null, "y")]));

    [Fact]
    public async Task AnotherFormulaReadsTheValue()
    {
        var doc = Write(Plain.Value, "G", "Number", "WhilePrintingRecords ' late\nformula = {sales.amount} + _\n 1");
        Assert.Equal("Oslo 12.00 Bergen 202.00 Rome 42.00", await Print(Shown("Number", "formula = {@G} + 1", doc: doc)));
        Assert.Equal("Oslo 12.00 Bergen 202.00 Rome 42.00", await Print(Shown("Number", "{@G} + 1", syntax: "Crystal", doc: doc)));
        // EvaluateAfter wants the other formula in the report.
        doc = Place(doc, "Details", "GField", "@G", "Formula", 3000);
        Assert.Equal("Oslo 11.00 10.00 Bergen 201.00 200.00 Rome 41.00 40.00", await Print(Shown("Number", "EvaluateAfter({@G})\nformula = {sales.amount}", doc: doc)));
        Assert.Equal("Oslo 11.00 10.00 Bergen 201.00 200.00 Rome 41.00 40.00", await Print(Shown("Number", "EvaluateAfter({@G}) : formula = {sales.amount}", doc: doc)));
    }

    private const string Part = "If {sales.amount} > _\n 20 Then ' it's big\n formula = 2\nElse\n formula = 1\nEnd If";

    [Fact]
    public async Task ASelectionReadsTheValue()
    {
        Assert.Equal("Bergen 2.00 Rome 2.00", await Print(Select(Shown("Number", Part), "{@F} = 2")));
        Assert.Equal("Bergen 2.00 Rome 2.00", await Print(Inside(Select(Shown("Number", Part), "{@F} = 2"))));
    }

    // This file stores its selection as a formula field, so it can have Basic syntax.
    [Theory]
    [InlineData("formula = {CReport_Models_Customer.CustomerName} = _\n \"Aker\" ' it's the first")]
    [InlineData("Rem the first\nIf {CReport_Models_Customer.CustomerName} = \"Aker\" Then\n formula = True\nElse\n formula = False\nEnd If")]
    [InlineData("formula = False : If {CReport_Models_Customer.CustomerID} < 2 Then formula = True")]
    [InlineData("Dim limit As Currency\nlimit = 2\nformula = {CReport_Models_Customer.CustomerID} < limit")]
    [InlineData("Dim limit As Number : limit = 2 ' it's one\nformula = {CReport_Models_Customer.CustomerID} _\n < limit")]
    // The first record has no name, and nothing reads the name there.
    [InlineData("If {CReport_Models_Customer.CustomerID} = 1 Then\n formula = True\nElse\n formula = {CReport_Models_Customer.CustomerName} > \"Zz\"\nEnd If", null)]
    [InlineData("formula = {CReport_Models_Customer.CustomerID} = 1\nIf {CReport_Models_Customer.CustomerID} = 2 Then formula = {CReport_Models_Customer.CustomerName} > \"Zz\"", null)]
    public async Task ASelectionInBasicSyntaxFindsItsRecords(string text, string? first = "Aker")
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "StringRangeCustomers.rpt")));
        var stored = doc.Layout.Scripts.Single(s => s is { Name: "Record Selection", Kind: "Formula field" });
        var file = doc.SetScript(new("", stored.Name, "Basic", "Boolean", text) { Kind = stored.Kind, Ordinal = stored.Ordinal });
        var rows = JsonSerializer.SerializeToElement(new[] { first, "Beech" }.Select((name, i) => new { CustomerID = i + 1, CustomerName = name, CustomerCity = "City" + i }));
        var edits = JsonSerializer.Deserialize<JsonElement>("""{"Customer interval":{"lower":null,"upper":"Aster & Wheel"}}""");
        string page = PrintedReport.ReadPage((await PrintedReport.RenderAsync(file, rows, edits)).Pdf, 1).Text;
        Assert.Contains("City0", page, StringComparison.Ordinal);
        Assert.DoesNotContain("City1", page, StringComparison.Ordinal);
    }

    // The formula engine evaluates a condition for each record. It has no total and no page.
    [Theory]
    [InlineData("formula = {sales.amount} > _\n 20 ' big", "Oslo")]
    [InlineData("If Sum({sales.amount}) > 20 Then ' always\n formula = {sales.amount} > 20\nElse\n formula = True\nEnd If", "Oslo")]
    [InlineData("WhilePrintingRecords\nformula = {sales.amount} > 20 And _\n Sum({sales.amount}) > 1", "Oslo")]
    [InlineData("Rem not the first\nformula = RecordNumber > 1", "Oslo")]
    [InlineData("formula = PageNumber > 1 ' later", "Oslo Bergen Rome")]
    [InlineData("formula = {@Total} > 1000", "Oslo Bergen Rome")]
    [InlineData("formula = {@Total} > 100", "")]
    public async Task ASectionConditionHidesItsRecords(string text, string shown)
    {
        var doc = Write(Plain.Value, "Total", "Number", "formula = Sum({sales.amount}) ' all");
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", Formula: text, Syntax: "Basic")])));
        Assert.Equal(shown, await Print(doc));
    }

    // The formula engine evaluates these for each record. The report engine takes a null as below 20 and reads no loop.
    [Theory]
    [InlineData("Dim limit As Number\nlimit = 20\nformula = {sales.amount} < limit", "Bergen Rome")]
    [InlineData("WhilePrintingRecords\nformula = {sales.amount} < 20", "Bergen Rome")]
    [InlineData("Dim i As Number\nformula = False\nFor i = 1 To 3\n If {sales.amount} = i * 100 Then formula = True\nNext i", "Oslo Rome")]
    [InlineData("WhilePrintingRecords\nformula = CDate(2026, 1, 1) + {sales.amount} > #3/1/2026#", "Oslo Rome")]
    public async Task ASectionConditionOfOneRecordKeepsItsRows(string text, string shown)
    {
        var doc = Open(Plain.Value.SetObjectFormat(new(new("", Section: Section(Plain.Value, "Details")), [new("SectionSuppress", Formula: text, Syntax: "Basic")])));
        (string, int?, string?)[] sales = [("Oslo", 10, null), ("Bergen", 200, null), ("Rome", null, null)];
        Assert.Equal(shown, await Print(doc, sales));
        Assert.Equal(shown, await Print(Inside(doc), sales));
    }

    [Theory]
    [InlineData("formula = {sales.amount} > _\n 20 ' big", "Oslo")]
    [InlineData("Rem not the first\nformula = RecordNumber > 1", "Oslo")]
    public async Task AnObjectConditionHidesItsField(string text, string shown)
    {
        int format = Plain.Value.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "City").FormatIndex!.Value;
        Assert.Equal(shown, await Print(Open(Plain.Value.SetObjectFormat(new(new("", format), [new("Suppress", Formula: text, Syntax: "Basic")])))));
    }

    [Fact]
    public async Task ARunningTotalAndASummaryAddTheValue()
    {
        var doc = Open(Shown("Number", Part).InsertRunningTotal(new("", "Run", "@F", "Sum") { Evaluate = new() { Formula = "formula = {sales.amount} > _\n 10 ' more", Syntax = "Basic" } }));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "RunField", new(8000, 0, 1500, 240)) { Binding = "#Run", BindingKind = "Running total" }));
        Assert.Equal("Oslo 1.00 Bergen 2.00 2.00 Rome 2.00 4.00", await Print(doc));
        Assert.Equal("Oslo 1.00 Bergen 2.00 Rome 2.00 5.00", await Print(Place(Write(Shown("Number", Part), "All", "Number", "formula = Sum({@F}) ' all"), "Report footer", "AllField", "@All", "Formula", 5000)));
    }

    [Fact]
    public async Task AGroupTakesTheValue()
    {
        // The editor offers a number group for a formula of numbers. Its text can change afterwards.
        var doc = Write(Plain.Value, "Part", "Number", "{sales.amount}", "Crystal");
        doc = Open(doc.InsertGroup(new("", "@Part", "Ascending", "sales.amount")));
        doc = Open(doc.SetScript(new("", "Part", "Basic", "Number", Part) { Ordinal = doc.Layout.Scripts.Single(s => s.Name == "Part").Ordinal }));
        Assert.Equal("1 Oslo 10.00 2 Bergen Rome 240.00", await Print(doc));
        Assert.Equal("1 Oslo 10.00 2 Bergen Rome 240.00", await Print(Inside(doc)));
    }
}
