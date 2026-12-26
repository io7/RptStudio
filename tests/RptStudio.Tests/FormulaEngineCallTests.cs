using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// The report engine calculates only the formulas that are known to be alike in Crystal. The formula engine calculates the
// others, also beside a total, a variable or WhilePrintingRecords. Units are 1, 2 and 4 here, and Low is -1, 0 and 1.
public sealed class FormulaEngineCallTests
{
    private const string Printing = "WhilePrintingRecords; ";

    private static async Task<string> Values(ReportDocument doc, IEnumerable<Dictionary<string, object?>>? rows = null)
    {
        var (text, warnings) = await PrintAsync(doc, rows: rows ?? Rows().Take(3));
        Assert.Empty(warnings);
        return Lines(text);
    }

    private static string Lines(string text) => string.Join(" | ", text.Split('\n').Select(line => line[..line.LastIndexOf('K')].Trim()));

    // Every function has its value in a plain formula, beside WhilePrintingRecords, beside a total and in a formula that reads it.
    [Theory]
    [InlineData("Sqr({Crew.Units} * {Crew.Units})", "1.00 | 2.00 | 4.00")]
    [InlineData("Sgn({Crew.Low}) * 3", "-3.00 | 0.00 | 3.00")]
    [InlineData("Round(Exp(Log({Crew.Units})), 4)", "1.00 | 2.00 | 4.00")]
    [InlineData("Round(Sin({Crew.Low}) ^ 2 + Cos({Crew.Low}) ^ 2, 6)", "1.00 | 1.00 | 1.00")]
    [InlineData("MRound({Crew.Units} * 5, 4)", "4.00 | 12.00 | 20.00")]
    [InlineData("UBound(Split(\"a,b,c\", \",\")) + {Crew.Units}", "4.00 | 5.00 | 7.00")]
    [InlineData("Sum([1, 2, {Crew.Units}])", "4.00 | 5.00 | 7.00")]
    [InlineData("Maximum([2, {Crew.Units}])", "2.00 | 2.00 | 4.00")]
    [InlineData("Minimum([2, {Crew.Units}])", "1.00 | 2.00 | 2.00")]
    [InlineData("Average([0, {Crew.Units}])", "0.50 | 1.00 | 2.00")]
    [InlineData("Count([5, 6, {Crew.Units}])", "3.00 | 3.00 | 3.00")]
    [InlineData("SLN(1000, 100, 9) * {Crew.Units}", "100.00 | 200.00 | 400.00")]
    [InlineData("Round(Pmt(0, 10, 1000) * {Crew.Units}, 2)", "-100.00 | -200.00 | -400.00")]
    [InlineData("RGB(1, 0, 0) * {Crew.Units}", "1.00 | 2.00 | 4.00")]
    [InlineData("If ({Crew.Units} > 1) Xor ({Crew.Units} > 2) Then 1 Else 0", "0.00 | 1.00 | 0.00")]
    [InlineData("If ({Crew.Units} > 1) Eqv ({Crew.Units} > 2) Then 1 Else 0", "1.00 | 0.00 | 1.00")]
    [InlineData("If ({Crew.Units} > 1) Imp ({Crew.Units} > 2) Then 1 Else 0", "1.00 | 0.00 | 1.00")]
    [InlineData("If {Crew.Units} In 1 _To 4 Then 1 Else 0", "0.00 | 1.00 | 1.00")]
    [InlineData("If DateTimeValue(2026, 1, {Crew.Units}) > CDateTime(2026, 1, 1, 12, 0, 0) Then 1 Else 0", "0.00 | 1.00 | 1.00")]
    [InlineData("If IsTime({Crew.Key}) Then 0 Else {Crew.Units}", "1.00 | 2.00 | 4.00")]
    [InlineData("Hour(TimeValue({Crew.Units}, 4, 5))", "1.00 | 2.00 | 4.00")]
    [InlineData("If {Crew.Units} In 1 _To_ 4 Then 1 Else 0", "0.00 | 1.00 | 0.00")]
    [InlineData("If {Crew.Name} Like [\"A*\", \"*ia\"] Then 1 Else 0", "1.00 | 0.00 | 1.00")]
    [InlineData("If {Crew.Name} StartsWith [\"Be\", \"C\"] Then 1 Else 0", "0.00 | 1.00 | 1.00")]
    [InlineData("Local StringVar s := \"\"; If (s := s & {Crew.Name}) Like [\"x\", \"Ada\"] Then 1 Else 0", "1.00 | 0.00 | 0.00")]
    [InlineData("Select {Crew.Units} Case Is > 2: 9 Case 2: 5 Default: 1", "1.00 | 5.00 | 9.00")]
    [InlineData("If NumericText({Crew.Key}) Then 1 Else If NumericText(\"12\") Then 2 Else 3", "2.00 | 2.00 | 2.00")]
    [InlineData("{Crew.Units} % 50", "2.00 | 4.00 | 8.00")]
    [InlineData("Fix({Crew.Units} + 0.257, 2)", "1.25 | 2.25 | 4.25")]
    [InlineData("Fix(-{Crew.Units} - 0.257, 1)", "-1.20 | -2.20 | -4.20")]
    [InlineData("RoundUp({Crew.Low} * 2.5)", "-3.00 | 0.00 | 3.00")]
    [InlineData("Local NumberVar i; Local NumberVar s := 0; For i := 1 To 3 Do s := s + {Crew.Units}; s", "3.00 | 6.00 | 12.00")]
    [InlineData("Local NumberVar i; Local NumberVar s := 0; For i := 1 To 9 Do (If i = 4 Then Exit For Else s := s + i); s * {Crew.Units}", "6.00 | 12.00 | 24.00")]
    [InlineData("Local NumberVar s := {Crew.Units}; While s < 10 Do s := s * 3; s", "27.00 | 18.00 | 12.00")]
    [InlineData("Local NumberVar s := {Crew.Units}; Do s := s * 3 While s < 10; s", "27.00 | 18.00 | 12.00")]
    [InlineData("Local NumberVar Array a; Redim a[2]; a[2] := {Crew.Units}; a[1] + a[2]", "1.00 | 2.00 | 4.00")]
    [InlineData("Local NumberVar Array a := [7, 8]; Redim Preserve a[3]; a[3] := {Crew.Units}; a[1] + a[3]", "8.00 | 9.00 | 11.00")]
    [InlineData("NumberVar x; x := {Crew.Units} % 50; x", "2.00 | 4.00 | 8.00")]
    // From Friday 6 March 2026 to Monday 9, Tuesday 10 and Thursday 12: one Sunday, and no whole week.
    [InlineData("DateDiff(\"ww\", Date(2026, 3, 6), Date(2026, 3, 8 + {Crew.Units}))", "1.00 | 1.00 | 1.00")]
    [InlineData("DateDiff(\"w\", Date(2026, 3, 6), Date(2026, 3, 6 + 7 * {Crew.Units}))", "1.00 | 2.00 | 4.00")]
    [InlineData("Day(DateSerial(2026, 1 + {Crew.Units}, 0))", "31.00 | 28.00 | 30.00")]
    public async Task ANumberIsTheSameInEveryKindOfFormula(string formula, string expected) => await Everywhere("Number", formula, expected);

    [Theory]
    [InlineData("Join(Split(\"a,b\", \",\"), {Crew.Name})", "aAdab | aBeab | aCiab")]
    [InlineData("Join(Filter([\"Ada\", \"Bea\", \"Eva\"], \"a\"), \"-\")", "Ada-Bea-Eva | Ada-Bea-Eva | Ada-Bea-Eva")]
    [InlineData("WeekdayName({Crew.Units}, True, crMonday)", "Mon | Tue | Thu")]
    [InlineData("{Crew.Name}[2 To 3]", "da | ea | ia")]
    [InlineData("{Crew.Name}[1]", "A | B | C")]
    [InlineData("ToText({Crew.Units} + 0.5, 0)", "2 | 3 | 5")]
    public async Task ATextIsTheSameInEveryKindOfFormula(string formula, string expected) => await Everywhere("String", formula, expected);

    // The report engine rounds what it compares with a whole number: 2 = 2.4 is true there. Units is 1, 2 and 4, and a Key has two letters.
    [Theory]
    [InlineData("2 < {Crew.Units} + 0.4", "False | True | True")]
    [InlineData("-Length({Crew.Key}) > -2.4", "True | True | True")]
    [InlineData("(Length({Crew.Key}) + 1) = 3.4", "False | False | False")]
    [InlineData("Length({Crew.Key}) In [2.4, 3.5]", "False | False | False")]
    [InlineData("2 In 2.4 To 9", "False | False | False")]
    [InlineData("3 < {Crew.Units} * 10000000000", "True | True | True")]
    public async Task AWholeNumberIsComparedWithADecimal(string formula, string expected) => await Everywhere("Boolean", formula, expected);

    [Theory]
    [InlineData("Boolean", "Count({Crew.Key}) < 3.4", "True | True | True")]
    [InlineData("Boolean", "PageNumber < 1.4", "True | True | True")]
    [InlineData("Number", "Select Length({Crew.Key}) Case 2.4: 1 Default: 2", "2.00 | 2.00 | 2.00")]
    public async Task ACountIsComparedWithADecimal(string type, string formula, string expected) => Assert.Equal(expected, await Values(Formula(New, type, formula)));

    // A formula with a variable has no other formula that reads the variable here, so the plain place holds for it too.
    private static async Task Everywhere(string type, string formula, string expected)
    {
        Assert.Equal(expected, await Values(Formula(New, type, formula)));
        Assert.Equal(expected, await Values(Formula(New, type, Printing + formula)));
        var asked = Open(New.SetScript(new("", "Asked", "Crystal", type, formula)));
        Assert.Equal(expected, await Values(Formula(asked, type, "If Count({Crew.Key}) = 3 Then {@Asked}")));
        if (formula.Contains(';', StringComparison.Ordinal)) return;
        Assert.Equal(expected, await Values(Formula(New, type, $"If Count({{Crew.Key}}) = 3 Then ({formula})")));
        Assert.Equal(expected, await Values(Formula(New, type, "WhileReadingRecords; " + formula)));
    }

    [Theory]
    [InlineData("({Crew.Units} > 1) Xor ({Crew.Low} = 1)", "K1")]
    [InlineData("Sqr({Crew.Units}) >= 2", "K2")]
    [InlineData("{Crew.Units} In 1 _To 4", "K1 K2")]
    [InlineData("{Crew.Name} Like [\"A*\", \"*ia\"]", "K0 K2")]
    [InlineData("Maximum([2, {Crew.Units}]) = 4", "K2")]
    [InlineData("{Crew.Units} In UpFrom 2", "K1 K2")]
    [InlineData("CCur({Crew.Units}) >= $2", "K1 K2")]
    [InlineData("2 < {Crew.Units} + 0.4", "K1 K2")]
    public async Task AConditionThatOnlyTheFormulaEngineKnowsHoldsInASelectionAndASuppression(string condition, string expected)
    {
        var rows = Rows().Take(3).ToArray();
        Assert.Equal(expected.Split(' '), (await PrintAsync(Select(New, condition), rows: rows)).Text.Split('\n'));
        var hidden = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")), [new("SectionSuppress", "false", Formula: condition, Syntax: "Crystal")])));
        Assert.Equal(new[] { "K0", "K1", "K2" }.Except(expected.Split(' ')), (await PrintAsync(hidden, rows: rows)).Text.Split('\n'));
    }

    // The report engine has the value of this total in a branch.
    [Fact]
    public async Task ATotalInABranchReadsEveryRecord() =>
        Assert.Equal("0.00 | 4.00 | 4.00", await Values(Formula(New, "Number", "If {Crew.Units} > 1 Then NthLargest(1, {Crew.Units}) Else 0")));

    [Fact]
    public async Task ASelectionInASubreportKnowsAParameterWithoutAnAnswer()
    {
        var child = Select(Parameter(New, new() { Name = "Least", Type = "Number", Optional = true }), "HasValue({?Least}) Or 2 < {Crew.Units}");
        Assert.Equal("K2", (await InSubreport(child, [.. Rows().Take(3)])).Text);
    }

    [Theory]
    [InlineData("formula = NextValue({Crew.Units})", "2.00 | 4.00 | ")]
    [InlineData("formula = PreviousValue({Crew.Units})", " | 1.00 | 2.00")]
    [InlineData("formula = Sqr(NextValue( _\n{Crew.Units}) * 2)", "2.00 | 2.83 | ")]
    [InlineData("formula = Sqr(NextValue({Crew.Units}) * NextValue({Crew.Units}))", "2.00 | 4.00 | ")]
    public async Task ABasicFormulaReadsTheRecordBesideIt(string formula, string expected) =>
        Assert.Equal(expected, await Values(Formula(New, "Number", formula, "Basic")));

    // The converter hides nothing on the first record where a condition reads Previous. A branch that is not taken does not read it.
    [Fact]
    public async Task AConditionReadsPreviousOnlyInTheBranchThatItTakes()
    {
        const string condition = "Sqr(If OnFirstRecord Then 4 Else Previous({Crew.Units}) * 0) > 1";
        var doc = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")), [new("SectionSuppress", "false", Formula: condition, Syntax: "Crystal")])));
        Assert.Equal("K1 | K2", (await PrintAsync(doc, rows: Rows().Take(3))).Text.Replace("\n", " | "));
    }

    // The last line break takes no room, also where the formula has its value from the formula engine.
    [Theory]
    [InlineData("\"A\" & CStr(Sqr({Crew.Units}))", " & Chr(10)")]
    [InlineData("\"A\" & CStr(Sqr({Crew.Units}))", " & Chr(\n 13) & Chr(10)")]
    public async Task ALineBreakAtTheEndPrintsNoLine(string formula, string end)
    {
        async Task<double> Place(string text)
        {
            var doc = Formula(New, "String", text);
            var field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "AnswerField");
            byte[] file = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("CanGrow", "true")]));
            using var pdf = UglyToad.PdfPig.PdfDocument.Open((await RptStudio.Printing.PrintedReport.RenderAsync(file, Data(rows: Rows().Take(3)))).Pdf);
            return pdf.GetPage(1).GetWords().Single(word => word.Text == "K2").BoundingBox.Bottom;
        }
        Assert.Equal(await Place(formula), await Place(formula + end), 1);
        Assert.NotEqual(await Place(formula), await Place(formula + end + end), 1);
    }

    // The formula engine writes a number in English only, and takes no time in DateDiff. A text without a number of places keeps its comma.
    [Theory, Culture("nb-NO")]
    [InlineData("WhilePrintingRecords; ToText({Crew.Units} + 0.5, 0)", "2 | 3 | 5")]
    [InlineData("\"Sum \" & ToText(Sum({Crew.Units}) * 1234.5)", "Sum 8641,5 | Sum 8641,5 | Sum 8641,5")]
    [InlineData("\"Sum \" & ToText(Sum({Crew.Units}) / 2, 0)", "Sum 4 | Sum 4 | Sum 4")]
    [InlineData("WhilePrintingRecords; ToText(Select {Crew.Units} Case 1, 2, 3: 10 Default: 20, 0)", "10 | 10 | 20")]
    public async Task TheTextOfANumberBesideATotalKeepsTheLanguage(string formula, string expected) => Assert.Equal(expected, await Values(Formula(New, "String", formula)));

    // A text field beside arithmetic. 12.5 is no number in Norwegian, and main's print had it.
    [Theory, Culture("nb-NO")]
    [InlineData("ToNumber({Crew.Name}) * 2", "25.00 | 25.00 | ")]
    [InlineData("If IsNumeric({Crew.Name}) Then ToNumber({Crew.Name}) * 2 Else -1", "25.00 | 25.00 | -1.00")]
    [InlineData("If IsNumeric({Crew.Name}) Then ToNumber({Crew.Name}) * Count({Crew.Units}) Else -1", "37.50 | 37.50 | -1.00")]
    [InlineData("If IsNumeric({Crew.Name}) Then Round(ToNumber({Crew.Name}), 1) Else 0", "12.50 | 12.50 | 0.00")]
    [InlineData("// \"A\"\nToNumber({Crew.Name}) % 50", "25.00 | 25.00 | ")]
    // The report engine keeps a formula with IsDate, with Val around the text as on main.
    [InlineData("If IsNumeric({Crew.Name}) Then ToNumber({Crew.Name}) * 2 Else If IsDate({Crew.Name}) Then 0 Else -1", "25.00 | 24.00 | 0.00")]
    public async Task ATextWithDecimalsIsANumberInBothForms(string formula, string expected)
    {
        var rows = Rows().Take(3).ToArray();
        foreach (var (row, name) in rows.Zip(["12.5", "12,5", "x"])) row["Crew.Name"] = name;
        Assert.Equal(expected, await Values(Formula(New, "Number", formula), rows));
    }

    [Theory, Culture("en-US")]
    [InlineData("Number", "Local NumberVar n := 0; If IsDate({Crew.Name}) Then n := 1; n", "1.00 | 0.00 | 1.00")]
    [InlineData("Number", "WhilePrintingRecords; Local NumberVar n := 0; If IsDate({Crew.Name}) Then n := 1; n", "1.00 | 0.00 | 1.00")]
    [InlineData("String", "If IsDate({Crew.Name}) Then ToText(Count({Crew.Units}) * 1.5, 1) Else \"-\"", "4.5 | - | 4.5")]
    [InlineData("Number", "WhilePrintingRecords; If IsDate({Crew.Name}) Then Year(#3/5/2026#) Else 0", "2,026.00 | 0.00 | 2,026.00")]
    public async Task ATextWithPeriodsIsADateToo(string type, string formula, string expected)
    {
        var rows = Rows().Take(3).ToArray();
        foreach (var (row, name) in rows.Zip(["05.03.2026", "x", "2026-03-05"])) row["Crew.Name"] = name;
        Assert.Equal(expected, await Values(Formula(New, type, formula), rows));
    }

    [Theory, Culture("en-US")]
    [InlineData("5 + (If {@Dated} = 1 Then 2)", "7.00 | 5.00 | 7.00")]
    [InlineData("If {@Dated} = 1 Then Length({Crew.Name}) Else 2.6", "10.00 | 2.60 | 10.00")]
    [InlineData("If {@Dated} = 1 Then Count({Crew.Units}) Else 2.6", "3.00 | 2.60 | 3.00")]
    [InlineData("If IsDate({Crew.Name}) Then {@Open} Else 0", "2.00 | 0.00 | 5.00")]
    [InlineData("{@Dated} * {@Open}", "2.00 | 0.00 | 5.00")]
    [InlineData("{@Dated}", "1.00 | 1.00", "{@Dated} = 1 And Length({Crew.Key}) <= {Crew.Units} + 1.5")]
    [InlineData("{@Dated}", "1.00 | 1.00", "{@Dated} = 1 And {@Open} > 0")]
    [InlineData("{@Dated}", "1.00 | 1.00", "5 < {@Long}")]
    [InlineData("{@Dated}", "1.00 | 1.00", "IsDate({Crew.Name}) And {@Open} > 0")]
    public async Task AFormulaReadsThatATextWithPeriodsIsADate(string formula, string expected, string? selection = null)
    {
        var rows = Rows().Take(3).ToArray();
        foreach (var (row, name) in rows.Zip(["05.03.2026", "x", "2026-03-05"])) row["Crew.Name"] = name;
        var doc = Open(New.SetScript(new("", "Dated", "Crystal", "Number", "If IsDate({Crew.Name}) Then 1 Else 0")));
        doc = Open(doc.SetScript(new("", "Long", "Crystal", "Number", "If {@Dated} = 1 Then Length({Crew.Name}) Else 2.6")));
        doc = Formula(Open(doc.SetScript(new("", "Open", "Crystal", "Number", "If Length({Crew.Key}) <= {Crew.Units} Then 5 Else 2"))), "Number", formula);
        Assert.Equal(expected, await Values(selection == null ? doc : Select(doc, selection), rows));
    }

    [Theory, Culture("en-US")]
    [InlineData("ToText(ToNumber({Crew.Name}) * Count({Crew.Units}), 0)", "3,704 |  | 8")]
    [InlineData("WhilePrintingRecords; ToText(ToNumber({Crew.Name}), 2)", "1,234.50 |  | 2.50")]
    [InlineData("WhilePrintingRecords; ToText(Sqr(ToNumber({Crew.Name})), 2)", "35.14 |  | 1.58")]
    [InlineData("WhilePrintingRecords; Local NumberVar n := ToNumber({Crew.Name}); ToText(n, 2)", "1,234.50 |  | 2.50")]
    [InlineData("WhilePrintingRecords; Local NumberVar n := 0; If IsNumeric({Crew.Name}) Then n := ToNumber({Crew.Name}); ToText(n, 2)", "1,234.50 | 0.00 | 2.50")]
    [InlineData("ToText(ToNumber({Crew.Name}) % Sum({Crew.Units}), 1)", "17,635.7 |  | 35.7")]
    public async Task ANumberInATextPrintsBesideATotal(string formula, string expected)
    {
        var rows = Rows().Take(3).ToArray();
        foreach (var (row, name) in rows.Zip(["1,234.50", "x", "2.5"])) row["Crew.Name"] = name;
        Assert.Equal(expected, await Values(Formula(New, "String", formula), rows));
    }

    [Theory]
    [InlineData("WhilePrintingRecords; ToText(DateDiff(\"n\", Time(8, 0, 0), Time(17, 30, {Crew.Units})), 0)", "570 | 570 | 570")]
    [InlineData("WhilePrintingRecords; ToText(DateDiff(\"n\", Time(8, 0, 0), Time(17, 30, 0)) / 4, 0) & {Crew.Key}", "143K0 | 143K1 | 143K2")]
    [InlineData("If Sum({Crew.Units}) > 1 Then ToText(DateDiff(\"n\", Time(8, 0, 0), Time(17, 30, 0)), 0) Else \"\"", "570 | 570 | 570")]
    public async Task ATimeInDateDiffPrintsBesideATotal(string formula, string expected) => Assert.Equal(expected, await Values(Formula(New, "String", formula)));

    // The formula engine does not know this form of a date.
    [Theory, Culture("nb-NO")]
    [InlineData("If Count({Crew.Units}) = 3 Then Day(CDate({Crew.Name})) Else 2.6")]
    [InlineData("If Count({Crew.Units}) = 3 And IsDate({Crew.Name}) Then Day(CDate({Crew.Name})) Else 2.6")]
    [InlineData("WhilePrintingRecords; Val(ToText(CDate({Crew.Name}), \"dd\"))")]
    [InlineData("If Count({Crew.Units}) = 3 Then Day(CDate(Left({Crew.Name}, 10))) Else 2.6")]
    public async Task ADateInATextKeepsTheFormOfTheLanguage(string formula)
    {
        var rows = Rows().Take(3).ToArray();
        foreach (var (row, name) in rows.Zip(["05.03.2026", "06.03.2026", "07.03.2026"])) row["Crew.Name"] = name;
        Assert.Equal("5.00 | 6.00 | 7.00", await Values(Formula(New, "Number", formula), rows));
    }

    // The converter puts Val around a text field beside a minus, a product or a quotient, and the text printed as 0.
    [Theory]
    [InlineData("String", "If {Crew.Units} * 2 > 3 Then {Crew.Name} Else {Crew.Key}", "K0 | Bea | Cia")]
    [InlineData("String", "If {Crew.Units} - 1 > 0 Then UCase({Crew.Name}) Else {Crew.Name}", "Ada | BEA | CIA")]
    [InlineData("String", "If {Crew.Units} % 50 > 3 Then {Crew.Name} Else {Crew.Key}", "K0 | Bea | Cia")]
    [InlineData("String", "If Sum({Crew.Units}) / 2 > {Crew.Units} Then {Crew.Name} Else {Crew.Key}", "Ada | Bea | K2")]
    [InlineData("String", "If {Crew.Units} * 2 > 3 Then Maximum({Crew.Name}) Else {Crew.Name} + {Crew.Key}", "AdaK0 | Cia | Cia")]
    [InlineData("String", "If {Crew.Units} * 2 > 3 Then {Crew.Name} + Chr(45) + {Crew.Key} Else {Crew.Key}", "K0 | Bea-K1 | Cia-K2")]
    [InlineData("Number", "Len({Crew.Name}) * 2", "6.00 | 6.00 | 6.00")]
    [InlineData("Number", "-Len({Crew.Name})", "-3.00 | -3.00 | -3.00")]
    [InlineData("Number", "Len({Crew.Name}) / {Crew.Units}", "3.00 | 1.50 | 0.75")]
    public async Task ATextFieldBesideArithmeticIsAText(string type, string formula, string expected)
    {
        var doc = Formula(New, type, formula);
        Assert.Equal(expected, await Values(doc));
        Assert.Equal(expected, Lines((await InSubreport(doc, [.. Rows().Take(3)])).Text));
    }

    // Crystal takes no text here. A file has one where its column was a number once, and the print calculates with it. ToNumber has no
    // value for a word, as without the product.
    [Theory]
    [InlineData("{Crew.Low} * 2", "24.00 | 14.00 | 0.00")]
    [InlineData("-{Crew.Low}", "-12.00 | -7.00 | 0.00")]
    [InlineData("Sum({Crew.Low}) / 2", "9.50 | 9.50 | 9.50")]
    [InlineData("Round({Crew.Low}, 0) * 2", "24.00 | 14.00 | 0.00")]
    [InlineData("Abs({Crew.Low}) - 5", "7.00 | 2.00 | -5.00")]
    [InlineData("Maximum({Crew.Low}) - Minimum({Crew.Low})", "12.00 | 12.00 | 12.00")]
    [InlineData("If {Crew.Units} * 2 > 3 Then {Crew.Low} Else 1", "1.00 | 7.00 | 0.00")]
    [InlineData("If {Crew.Units} * 2 > 3 Then {Crew.Low} Else {Crew.Low}", "12.00 | 7.00 | 0.00")]
    [InlineData("If {Crew.Low} > 7 Then {Crew.Units} * 2 Else 0", "2.00 | 0.00 | 0.00")]
    [InlineData("If {Crew.Low} > {?Top} Then {Crew.Units} * 2 Else 0", "2.00 | 0.00 | 0.00")]
    [InlineData("If {Crew.Units} * 2 > 3 Then {Crew.Low} Else {#Rows}", "1.00 | 7.00 | 0.00")]
    [InlineData("If Maximum({Crew.Low}) > 9 Then Sum({Crew.Low}) * 2 Else 0", "38.00 | 38.00 | 38.00")]
    [InlineData("If {Crew.Low} > {Crew.Low} - 1 Then {Crew.Low} - 1 Else 0", "11.00 | 6.00 | -1.00")]
    [InlineData("Val({Crew.Key}) * 2", "24.00 | 14.00 | 0.00")]
    [InlineData("ToNumber({Crew.Key}) * 2", "24.00 | 14.00 | ")]
    [InlineData("If IsNumeric({Crew.Key}) Then ToNumber({Crew.Key}) * 2 Else -1", "24.00 | 14.00 | -1.00")]
    public async Task ANumberThatIsStoredAsATextStillCounts(string formula, string expected)
    {
        var rows = Rows().Take(3).ToArray();
        foreach (var (row, key) in rows.Zip(["12", "7", "x"])) row["Crew.Key"] = key;
        var doc = Open(Parameter(New, new() { Name = "Top", Type = "Number" }).InsertRunningTotal(new("", "Rows", "Crew.Units", "Count")));
        // The editor writes the number Low, and the file gets the text Key in its place.
        byte[] file = Stored(Formula(doc, "Number", formula), "{Crew.Low}", "{Crew.Key}");
        var answers = new { One = "", List = new[] { "" }, Range = new { lower = "", upper = "" }, Mix = new[] { "" }, Top = 7 };
        Assert.Equal(expected, string.Join(" | ", (await PrintAsync(file, Data(answers, rows))).Text.Split('\n').Select(line => line.Contains(' ') ? line[..line.LastIndexOf(' ')] : "")));
    }

    // The formula engine has no Picture, and the editor refuses it. The report engine still ignores the case of the other text.
    [Fact]
    public async Task AFunctionThatOnlyTheReportEngineHasPrints()
    {
        var doc = Formula(New, "String", "If {Crew.Name} = {?One} Then {Crew.Key} & StrCmp ({Crew.Name}, \"x-xx\") Else {Crew.Name}");
        var answers = new { One = "ADA", List = new[] { "" }, Range = new { lower = "", upper = "" }, Mix = new[] { "" } };
        Assert.Equal("K0A-da | Bea | ", Lines((await PrintAsync(Stored(doc, "StrCmp (", "Picture("), Data(answers, Rows(["Ada", "Bea", null])))).Text));
    }

    // A file with another text of the same length in its formulas. Each record has a mask of its own over its bytes.
    private static byte[] Stored(ReportDocument doc, string from, string to) => NativeReportFixture.ReplaceContents(doc.SaveDesign(new()), "", contents =>
    {
        byte[] raw = ContentsCodec.Decode(contents);
        byte[] Masked(string text, int mask) => [.. text.Select(c => (byte)(c ^ mask))];
        for (int mask = 0, at; mask < 256; mask++)
            while ((at = raw.AsSpan().IndexOf(Masked(from, mask))) >= 0) Masked(to, mask).CopyTo(raw, at);
        return ContentsCodec.Encode(raw, contents);
    });

    private static ReportDocument Headed => Open(New.InsertControl(new("", Section(New, "Report header"), "Text", "Heading", new(0, 0, 2400, 260), "Heading")));

    // The report engine compiles each formula and condition, also where no record needs it.
    [Theory]
    [InlineData("Sqr({Crew.Units}) > 1")]
    [InlineData("({Crew.Units} > 1) Xor ({Crew.Low} = 1)")]
    [InlineData("{Crew.Name} Like [\"A*\", \"*ia\"]")]
    [InlineData("{Crew.Units} In 1 _To 4")]
    [InlineData("DateTime(Date(2026, 1, {Crew.Units}), Time(8, 0, 0)) > DateTime(2026, 1, 1, 0, 0, 0)")]
    public async Task AReportWithoutRecordsPrintsItsHeading(string condition)
    {
        foreach (var doc in new[] { Formula(Headed, "Boolean", condition), Select(Headed, condition),
            Open(Headed.SetObjectFormat(new(new("", Section: Section(Headed, "Details")), [new("SectionSuppress", "false", Formula: condition, Syntax: "Crystal")]))) })
        {
            Assert.Equal("Heading", (await PrintAsync(doc, rows: [])).Text);
            Assert.Equal("Heading", (await InSubreport(doc, [])).Text);
        }
    }

    [Fact]
    public async Task AFormulaWithTheClockNeedsNoRecord()
    {
        var doc = Formula(Headed, "Number", "If {Crew.Units} = 1 And CurrentDate > Date(2020, 1, 1) Then Sqr({Crew.Units}) Else 0");
        Assert.Equal("Heading", (await PrintAsync(doc, rows: [])).Text);
        Assert.Equal("Heading", (await InSubreport(doc, [])).Text);
    }

    // A heading has its value without a record too, also beside a function that the report engine lacks.
    [Fact]
    public async Task AReportWithoutRecordsPrintsTheFormulaOfItsHeading()
    {
        foreach (string text in new[] { "Sqr(PageNumber + 3)", "If CurrentDate > Date(2020, 1, 1) Then Sqr(4) Else 1" })
        {
            var doc = Formula(New, "Number", text, section: "Report header");
            Assert.Equal("2.00", (await PrintAsync(doc, rows: [])).Text);
            Assert.Equal("2.00", (await InSubreport(doc, [])).Text);
        }
    }

    // The report engine gives a choice the type of its first value, and a comparison the type of its left side. Units is 0.4, 2.4 and 3,
    // the formula Two and the running total Rows have a whole number, and Mixed only for the last record.
    [Theory]
    [InlineData("If {Crew.Key} = \"K2\" Then Length({Crew.Key}) Else {Crew.Units}", "0.40 | 2.40 | 2.00")]
    [InlineData("If {Crew.Key} = \"K2\" Then Count({Crew.Key}) Else {Crew.Units}", "0.40 | 2.40 | 3.00")]
    [InlineData("1 + (If {Crew.Key} = \"K2\" Then PageNumber Else {Crew.Units})", "1.40 | 3.40 | 2.00")]
    [InlineData("If {Crew.Key} = \"K2\" Then -Length({Crew.Key}) Else If {Crew.Key} = \"K1\" Then 5 Else {Crew.Units}", "0.40 | 5.00 | -2.00")]
    [InlineData("If {Crew.Key} = \"K2\" Then (If {Crew.Units} > 1 Then 3 Else 4) Else {Crew.Units}", "0.40 | 2.40 | 3.00")]
    [InlineData("IIf({Crew.Key} = \"K2\", InStr({Crew.Key}, \"2\"), {Crew.Units})", "0.40 | 2.40 | 2.00")]
    [InlineData("Switch({Crew.Key} = \"K2\", 1 + 1, True, {Crew.Units})", "0.40 | 2.40 | 2.00")]
    [InlineData("Select {Crew.Key} Case \"K2\": Asc(\"A\") Default: {Crew.Units}", "0.40 | 2.40 | 65.00")]
    [InlineData("If {Crew.Key} = \"K2\" Then {@Two} Else {Crew.Units}", "0.40 | 2.40 | 2.00")]
    [InlineData("If {Crew.Key} = \"K2\" Then Count({Crew.Key}) Else {@Mixed}", "0.40 | 2.40 | 3.00")]
    [InlineData("If {Crew.Key} = \"K2\" Then {#Rows} Else {Crew.Units}", "0.40 | 2.40 | 3.00")]
    [InlineData("Choose(2, 1, {Crew.Units}) + 1", "1.40 | 3.40 | 4.00")]
    [InlineData("If {@Two} < {Crew.Units} Then 1 Else 0", "0.00 | 1.00 | 1.00")]
    [InlineData("If {Crew.Key} = \"K2\" Then Length({Crew.Key}) Else {@Rate}", "33.33 | 33.33 | 2.00")]
    [InlineData("Select {#Rows} Case {Crew.Units}: 5 Default: 0", "0.00 | 0.00 | 5.00")]
    [InlineData("Select {#Rows} Case 7, 1 To {Crew.Units}: 5 Default: 0", "0.00 | 5.00 | 5.00")]
    [InlineData("If {#Rows} < {Crew.Units} Then 1 Else 0", "0.00 | 1.00 | 0.00")]
    [InlineData("WhilePrintingRecords; If 2 < {@Mixed} Then 1 Else 0", "0.00 | 1.00 | 0.00")]
    [InlineData("If {@Two} < {Crew.Units} And Count({Crew.Key}) > 0 Then 1 Else 0", "0.00 | 1.00 | 1.00")]
    [InlineData("If RecordNumber <= Count({Crew.Key}) / 2 Then 1 Else 0", "1.00 | 0.00 | 0.00")]
    [InlineData("If Day(CDate(2026, 3, 2)) < 1.8 + Count({Crew.Key}) * 0.2 Then 1 Else 0", "1.00 | 1.00 | 1.00")]
    public async Task AFractionBesideAWholeNumberStays(string formula, string expected)
    {
        var rows = Rows().Take(3).ToArray();
        foreach (var (row, units) in rows.Zip([0.4, 2.4, 3.0])) row["Crew.Units"] = units;
        var doc = Open(New.SetScript(new("", "Two", "Crystal", "Number", "Length({Crew.Key})")));
        doc = Open(doc.SetScript(new("", "Mixed", "Crystal", "Number", "If {Crew.Key} = \"K2\" Then Length({Crew.Key}) Else {Crew.Units}")));
        doc = Open(doc.SetScript(new("", "Rate", "Crystal", "Number", "1 % 3")));
        doc = Open(doc.InsertRunningTotal(new("", "Rows", "Crew.Key", "Count")));
        Assert.Equal(expected, await Values(Formula(doc, "Number", formula), rows));
    }

    // Units is null in the second record and ends the formula there, also where the answer decides the rest.
    [Theory]
    [InlineData("If 2 < {Crew.Units} Or HasValue({?Least}) Then Sum({Crew.Units}) Else 0", null, "0.00 |  | 4.00")]
    [InlineData("If 2 < {Crew.Units} Or HasValue({?Least}) Then Sum({Crew.Units}) Else 0", 3, "4.00 |  | 4.00")]
    [InlineData("If {Crew.Units} > 2 Or HasValue({?Least}) Then Length({Crew.Key}) Else 0", null, "0.00 |  | 2.00")]
    [InlineData("If {Crew.Units} > 2 Or HasValue({?Least}) Then Length({Crew.Key}) Else 0", 3, "2.00 |  | 2.00")]
    [InlineData("If HasValue({?Least}) Or {Crew.Units} > 2 Then Sum({Crew.Units}) Else 0", null, "0.00 |  | 4.00")]
    [InlineData("If HasValue({?Least}) Or {Crew.Units} > 2 Then Sum({Crew.Units}) Else 0", 3, "4.00 | 4.00 | 4.00")]
    [InlineData("If HasValue({?Least}) And {?Least} > 2 Then Sgn(Sum({Crew.Units})) Else 5", null, "5.00 | 5.00 | 5.00")]
    [InlineData("If HasValue({?Least}) And {?Least} > 2 Then Sgn(Sum({Crew.Units})) Else 5", 3, "1.00 | 1.00 | 1.00")]
    [InlineData("If HasValue({?Least}) And IsDate(\"05.03.2026\") Then Length({Crew.Key}) Else 0", 3, "2.00 | 2.00 | 2.00")]
    [InlineData("Sqr(Count({Crew.Key}) + 1) * IIf(HasValue({?Least}), {Crew.Units}, 7.5)", null, "15.00 | 15.00 | 15.00")]
    [InlineData("Sqr(Count({Crew.Key}) + 1) * IIf(HasValue({?Least}), {Crew.Units}, 7.5)", 3, "0.00 |  | 8.00")]
    public async Task AFormulaAsksWhetherAParameterHasAnAnswer(string formula, int? answer, string expected)
    {
        var rows = Rows().Take(3).ToArray();
        rows[0]["Crew.Units"] = 0;
        rows[1]["Crew.Units"] = null;
        rows[2]["Crew.Units"] = 4;
        var doc = Formula(Parameter(New, new() { Name = "Least", Type = "Number", Optional = true }), "Number", formula);
        var answers = new Dictionary<string, object?> { ["One"] = "", ["List"] = new[] { "" }, ["Range"] = new { lower = "", upper = "" }, ["Mix"] = new[] { "" } };
        if (answer != null) answers["Least"] = answer;
        Assert.Equal(expected, string.Join(" | ", (await PrintAsync(doc, answers, rows)).Text.Split('\n').Select(line => line[..line.LastIndexOf('K')].Trim())));
    }

    // The null ends the condition, so its section shows.
    [Fact]
    public async Task AnAnswerDoesNotHideTheSectionOfANull()
    {
        var rows = Rows().Take(3).ToArray();
        rows[1]["Crew.Units"] = null;
        var doc = Parameter(New, new() { Name = "Least", Type = "Number", Optional = true });
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", "false", Formula: "{Crew.Units} > 2 Or HasValue({?Least})", Syntax: "Crystal")])));
        var answers = new { One = "", List = new[] { "" }, Range = new { lower = "", upper = "" }, Mix = new[] { "" }, Least = 3 };
        Assert.Equal("K1", (await PrintAsync(doc, answers, rows)).Text);
    }

    // Units is null in the second record. The selection reads the parameter One.
    [Theory]
    [InlineData("{Crew.Units} < {?Top}", 20, "K0 K2")]
    [InlineData("{Crew.Units} <> {?Top}", 4, "K0")]
    [InlineData("Not ({Crew.Units} = {?Top})", 4, "K0")]
    public async Task ASelectionWithAParameterTakesNoRecordWithANull(string condition, double answer, string expected)
    {
        var rows = Rows().Take(3).ToArray();
        rows[1]["Crew.Units"] = null;
        var doc = Select(Parameter(New, new() { Name = "Top", Type = "Number" }), condition);
        Assert.Equal(expected.Split(' '), (await PrintAsync(doc, new { One = "", List = new[] { "" }, Range = new { lower = "", upper = "" }, Mix = new[] { "" }, Top = answer }, rows)).Text.Split('\n'));
    }

    // The report engine has a whole number for Day. A parameter without an answer selects no record.
    [Theory]
    [InlineData("Day(CDate(2026, 1, {Crew.Units})) = {?Top}", null, "")]
    [InlineData("Day(CDate(2026, 1, {Crew.Units})) = {?Top}", 2, "K1")]
    [InlineData("Day(CDate(2026, 1, {Crew.Units})) In {?Top} To 4", 2, "K1 K2")]
    public async Task ASelectionComparesAPartOfADateWithAParameter(string condition, int? answer, string expected)
    {
        var doc = Select(Parameter(New, new() { Name = "Top", Type = "Number", Optional = true }), condition);
        var answers = new Dictionary<string, object?> { ["One"] = "", ["List"] = new[] { "" }, ["Range"] = new { lower = "", upper = "" }, ["Mix"] = new[] { "" } };
        if (answer != null) answers["Top"] = answer;
        Assert.Equal(expected.Split(' '), (await PrintAsync(doc, answers, Rows().Take(3))).Text.Split('\n'));
    }

    // The parameter of a link can have a fraction.
    [Theory]
    [InlineData("Count({Crew.Key}) >= {?Top}", 3.4, "0.00 | 0.00 | 0.00")]
    [InlineData("Count({Crew.Key}) = {?Top}", 3.0, "1.00 | 1.00 | 1.00")]
    public async Task ACountIsComparedWithAParameter(string condition, double answer, string expected)
    {
        var doc = Formula(Parameter(New, new() { Name = "Top", Type = "Number" }), "Number", $"If {condition} Then 1 Else 0");
        var answers = new { One = "", List = new[] { "" }, Range = new { lower = "", upper = "" }, Mix = new[] { "" }, Top = answer };
        Assert.Equal(expected, string.Join(" | ", (await PrintAsync(doc, answers, Rows().Take(3))).Text.Split('\n').Select(line => line[..line.LastIndexOf('K')].Trim())));
    }

    // A Global variable that a formula sets before it reads it is its own. One that it reads first counts on from the last record.
    [Theory]
    [InlineData("NumberVar x := {Crew.Units}; If x > 1 Then x := x * 10; x", "1.00 | 20.00 | 40.00")]
    [InlineData("WhilePrintingRecords; NumberVar x; x := x + {Crew.Units}; x", "1.00 | 3.00 | 7.00")]
    [InlineData("WhilePrintingRecords; NumberVar x; If {Crew.Units} = 1 Then x := 5; x + {Crew.Units}", "6.00 | 7.00 | 9.00")]
    public async Task AVariableKeepsItsValueOnlyWhereAFormulaReadsItFirst(string formula, string expected) => Assert.Equal(expected, await Values(Formula(New, "Number", formula)));

    [Theory]
    [InlineData("Global x As Number\nx = {Crew.Units}\nIf x > 1 Then x = x * 10\nFormula = x", "1.00 | 20.00 | 40.00")]
    [InlineData("WhilePrintingRecords\nGlobal x As Number\nx = x + {Crew.Units}\nFormula = x", "1.00 | 3.00 | 7.00")]
    [InlineData("WhilePrintingRecords\nGlobal a(2) As Number\na(1) = a(1) + {Crew.Units}\nFormula = a(1) + a(2)", "1.00 | 3.00 | 7.00")]
    public async Task ABasicVariableDoesTheSame(string formula, string expected) => Assert.Equal(expected, await Values(Formula(New, "Number", formula, "Basic")));

    // The report engine compares what the call gives. Its value has a type there, also where it is null. Units is null in the third record.
    [Theory]
    [InlineData("Number", "Sqr({Crew.Units} * {Crew.Units})", "If {@Asked} > 1.5 Then 1 Else 2", "2.00 | 1.00 | ")]
    [InlineData("Number", "Sqr({Crew.Units} * {Crew.Units})", "If {@Asked} = 1 Then 1 Else 2", "1.00 | 2.00 | ")]
    [InlineData("Number", "Sqr({Crew.Units} * {Crew.Units})", "If {@Asked} In 1.5 To 2.5 Then 1 Else 2", "2.00 | 1.00 | ")]
    [InlineData("Number", "Sqr({Crew.Units} * {Crew.Units})", "If IsNull({@Asked}) Then 5 Else {@Asked} * 2", "2.00 | 4.00 | 5.00")]
    [InlineData("Currency", "CCur(Sqr({Crew.Units} * {Crew.Units}))", "If {@Asked} > 1.5 Then 1 Else 2", "2.00 | 1.00 | ")]
    [InlineData("Boolean", "({Crew.Units} > 1) Xor False", "If {@Asked} Then 1 Else 2", "2.00 | 1.00 | ")]
    [InlineData("Boolean", "({Crew.Units} > 1) Xor False", "If {@Asked} = True Then 1 Else 2", "2.00 | 1.00 | ")]
    [InlineData("Boolean", "({Crew.Units} > 1) Xor False", "If Not {@Asked} Then 1 Else 2", "1.00 | 2.00 | ")]
    [InlineData("Date", "DateSerial(2026, {Crew.Units}, 1)", "If {@Asked} > Date(2026, 1, 15) Then 1 Else 2", "2.00 | 1.00 | ")]
    [InlineData("Date", "DateSerial(2026, {Crew.Units}, 1)", "If {@Asked} = Date(2026, 2, 1) Then 1 Else 2", "2.00 | 1.00 | ")]
    [InlineData("String", "Join(Split(\"a,b\", \",\"), ToText({Crew.Units}, 0))", "If {@Asked} = \"a2b\" Then 1 Else 2", "2.00 | 1.00 | ")]
    public async Task AFormulaComparesTheValueOfACall(string type, string asked, string formula, string expected)
    {
        var rows = Rows().Take(3).ToArray();
        rows[2]["Crew.Units"] = null;
        var doc = Formula(Open(New.SetScript(new("", "Asked", "Crystal", type, $"If Count({{Crew.Key}}) = 3 Then ({asked})"))), "Number", formula);
        var (text, warnings) = await PrintAsync(doc, rows: rows);
        Assert.Empty(warnings);
        Assert.Equal(expected, string.Join(" | ", text.Split('\n').Select(line => line[..line.LastIndexOf('K')].Trim())));
    }

    // A section reads the value of a call in its condition.
    [Theory]
    [InlineData("Number", "Sqr({Crew.Units} * {Crew.Units})", "{@Asked} > 1.5", "K0")]
    [InlineData("Boolean", "({Crew.Units} > 1) Xor False", "{@Asked}", "K0")]
    [InlineData("Boolean", "({Crew.Units} > 1) Xor False", "Not {@Asked}", "K1 K2")]
    public async Task ASuppressionReadsTheValueOfACall(string type, string asked, string condition, string expected)
    {
        var doc = Open(New.SetScript(new("", "Asked", "Crystal", type, $"If Count({{Crew.Key}}) = 3 Then ({asked})")));
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", "false", Formula: condition, Syntax: "Crystal")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal(expected.Split(' '), text.Split('\n'));
    }

    // The report engine cannot compile these in a subreport, and it compiles every formula there. The print pass has their values.
    [Theory, Culture("en-US")]
    [InlineData("Number", "WhilePrintingRecords; NumberVar w; w := w + Sqr({Crew.Units} * {Crew.Units}); w", "1.00 | 3.00 | 7.00")]
    [InlineData("Boolean", "WhilePrintingRecords; BooleanVar w; w := ({Crew.Units} > 1) Xor ({Crew.Units} > 2); w", "False | True | False")]
    [InlineData("Number", "WhilePrintingRecords; NumberVar w; w := Maximum([{Crew.Units}, 2]); w", "2.00 | 2.00 | 4.00")]
    // It has a balance of these itself.
    [InlineData("Number", "NumberVar n; n := n + 1; n", "1.00 | 2.00 | 3.00")]
    [InlineData("String", "WhilePrintingRecords; NumberVar n; n := n + 1; \"Visit \" & ToText(n, 0)", "Visit 1 | Visit 2 | Visit 3")]
    [InlineData("String", "WhilePrintingRecords; NumberVar w; w := w + {Crew.Units}; ToText(w, 2)", "1.00 | 3.00 | 7.00")]
    [InlineData("Number", "WhilePrintingRecords; NumberVar w; w := w + {Crew.Units}; w * 2", "2.00 | 6.00 | 14.00")]
    public async Task AVariableInASubreportNeedsNoFunctionOfTheReportEngine(string type, string formula, string expected)
    {
        var child = Formula(New, type, formula);
        var (text, warnings) = await InSubreport(child, [.. Rows().Take(3)]);
        Assert.Empty(warnings);
        Assert.Equal(expected, string.Join(" | ", text.Split('\n').Select(line => line[..line.LastIndexOf('K')].Trim())));
        Assert.DoesNotContain("print preview", (await InSubreport(child, [])).Text);
    }

    private static async Task<(string Text, IReadOnlyList<string> Warnings)> InSubreport(ReportDocument child, object[] rows)
    {
        var main = Open(ReportDocument.CreateFromTable("Main", [new("Id", TableColumnType.Number)]));
        var file = main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 600)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) });
        return await PrintAsync(file, JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object?> { ["Main.Id"] = 7 } }, subreports = new Dictionary<string, object?> { ["Lines"] = rows } }));
    }

    [Fact]
    public async Task AVariableOfTwoFormulasIsSharedBetweenThem()
    {
        var doc = Open(New.SetScript(new("", "First", "Crystal", "Number", "WhilePrintingRecords; NumberVar x := {Crew.Units} * 10; x")));
        doc = Formula(Place(doc, "Details", "FirstField", "@First", "Formula", 3000), "Number", "WhilePrintingRecords; EvaluateAfter({@First}); NumberVar x; x + 1");
        Assert.Equal("10.00 11.00 | 20.00 21.00 | 40.00 41.00", await Values(doc));
    }
}
