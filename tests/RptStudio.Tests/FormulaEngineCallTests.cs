using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// The report engine calculates only the formulas that are known to be alike in Crystal. The formula engine calculates the
// others, also beside a total, a variable or WhilePrintingRecords. Units are 1, 2 and 4 here, and Low is -1, 0 and 1.
public sealed class FormulaEngineCallTests
{
    private const string Printing = "WhilePrintingRecords; ";

    private static async Task<string> Values(ReportDocument doc)
    {
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        return string.Join(" | ", text.Split('\n').Select(line => line[..line.LastIndexOf('K')].Trim()));
    }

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
    [InlineData("If {Crew.Units} In 1 _To_ 4 Then 1 Else 0", "0.00 | 1.00 | 0.00")]
    [InlineData("If {Crew.Name} Like [\"A*\", \"*ia\"] Then 1 Else 0", "1.00 | 0.00 | 1.00")]
    [InlineData("If {Crew.Name} StartsWith [\"Be\", \"C\"] Then 1 Else 0", "0.00 | 1.00 | 1.00")]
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
    public async Task AConditionThatOnlyTheFormulaEngineKnowsHoldsInASelectionAndASuppression(string condition, string expected)
    {
        var rows = Rows().Take(3).ToArray();
        Assert.Equal(expected.Split(' '), (await PrintAsync(Select(New, condition), rows: rows)).Text.Split('\n'));
        var hidden = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")), [new("SectionSuppress", "false", Formula: condition, Syntax: "Crystal")])));
        Assert.Equal(new[] { "K0", "K1", "K2" }.Except(expected.Split(' ')), (await PrintAsync(hidden, rows: rows)).Text.Split('\n'));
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

    [Fact]
    public async Task AVariableOfTwoFormulasIsSharedBetweenThem()
    {
        var doc = Open(New.SetScript(new("", "First", "Crystal", "Number", "WhilePrintingRecords; NumberVar x := {Crew.Units} * 10; x")));
        doc = Formula(Place(doc, "Details", "FirstField", "@First", "Formula", 3000), "Number", "WhilePrintingRecords; EvaluateAfter({@First}); NumberVar x; x + 1");
        Assert.Equal("10.00 11.00 | 20.00 21.00 | 40.00 41.00", await Values(doc));
    }
}
