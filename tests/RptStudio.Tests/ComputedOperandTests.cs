using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// SAP documents that a formula cannot divide by zero and stops the report. The print names the formula instead of the
// infinity sign or an empty field. A start position or a length that Crystal refuses does the same.
public sealed class ComputedOperandTests
{
    private const string Zero = "Division by zero.";
    private const string Start = "Start position is less than 1 or not an integer.";
    private const string Length = "String length is less than 0 or not an integer.";

    // Low is -1, 0, 1, -1, 0, 1.
    [Theory]
    [InlineData("{Crew.Units} / {Crew.Low}", "Crystal", "row 2")]
    [InlineData("{Crew.Units} \\ {Crew.Low}", "Crystal", "row 2")]
    [InlineData("{Crew.Units} Mod {Crew.Low}", "Crystal", "row 2")]
    [InlineData("{Crew.Units} % {Crew.Low}", "Crystal", "row 2")]
    [InlineData("{Crew.Units} Mod 0.4", "Crystal", "row 1")]
    [InlineData("5 / 0", "Crystal", "row 1")]
    [InlineData("Formula = {Crew.Units} / {Crew.Low}", "Basic", "row 2")]
    public async Task ADivisionByZeroNamesTheFormulaAndItsRow(string formula, string syntax, string row)
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Formula(New, "Number", formula, syntax)));
        Assert.Equal($"@Answer on {row}: {Zero}", error.Message);
    }

    [Theory]
    [InlineData("Sum({Crew.Units}) / Sum({Crew.Low})")]
    [InlineData("Sum({Crew.Units}) % Sum({Crew.Low})")]
    [InlineData("If Sum({Crew.Units}) > 0 Then 1 / Sum({Crew.Low}) Else 0")]
    [InlineData("If Sum({Crew.Low}) <> 0 Or 5 / Sum({Crew.Low}) > 1 Then 1 Else 0")]
    [InlineData("WhilePrintingRecords; {Crew.Units} / Sum({Crew.Low})")]
    [InlineData("Formula = Sum({Crew.Units}) / Sum({Crew.Low})", "Basic")]
    public async Task ASummaryThatIsZeroCannotDivide(string formula, string syntax = "Crystal")
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Formula(New, "Number", formula, syntax, "Report footer")));
        Assert.Equal("@Answer: " + Zero, error.Message);
    }

    // Only a division that the formula reaches counts, and only one that prints.
    [Theory]
    [InlineData("If Sum({Crew.Low}) = 0 Then 0 Else Sum({Crew.Units}) / Sum({Crew.Low})", "0.00")]
    [InlineData("IIf(Sum({Crew.Low}) = 0, 7, Sum({Crew.Units}) / Sum({Crew.Low}))", "7.00")]
    [InlineData("If Sum({Crew.Low}) <> 0 And 5 / Sum({Crew.Low}) > 1 Then 1 Else 2", "2.00")]
    [InlineData("Sum({Crew.Low}) / Sum({Crew.Units})", "0.00")]
    [InlineData("Sum({Crew.Units}) / Count({Crew.Key})", "10.50")]
    [InlineData("Sum({Crew.Units}) % 50", "126.00")]
    [InlineData("2 + Sum({Crew.Units}) % (Count({Crew.Key}) + 4) * 2 // 50 % off", "1,262.00")]
    [InlineData("If Sum({Crew.Low}) = 0 Then Formula = 3 Else Formula = Sum({Crew.Units}) / Sum({Crew.Low})", "3.00", "Basic")]
    public async Task AGuardedSummaryPrintsItsValue(string formula, string expected, string syntax = "Crystal")
    {
        var (text, warnings) = await PrintAsync(Formula(New, "Number", formula, syntax, "Report footer"));
        Assert.Empty(warnings);
        Assert.Equal(expected, text.Split('\n')[^1]);
    }

    // Crystal rounds both operands of Mod and \ first, half away from zero, and x % y is x as a percentage of y.
    [Theory]
    [InlineData("If {Crew.Low} = 0 Then 0 Else {Crew.Units} / {Crew.Low}", "-1.00 0.00 4.00 -8.00 0.00 32.00")]
    [InlineData("{Crew.Units} % 4", "25.00 50.00 100.00 200.00 400.00 800.00")]
    [InlineData("{Crew.Units} Mod ({Crew.Low} + 2.5)", "1.00 2.00 0.00 0.00 1.00 0.00")]
    [InlineData("({Crew.Units} + 0.5) \\ ({Crew.Low} + 2.5)", "1.00 1.00 1.00 4.00 5.00 8.00")]
    public async Task ADivisionPrintsCrystalsValueForEachRecord(string formula, string expected)
    {
        var (text, warnings) = await PrintAsync(Formula(New, "Number", formula));
        Assert.Empty(warnings);
        Assert.Equal(expected.Split(' '), text.Split('\n').Select(line => line.Split(' ')[0]));
    }

    [Fact]
    public async Task ASelectionOrASuppressionThatDividesByZeroNamesTheRow()
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Select(New, "{Crew.Units} / {Crew.Low} > 0")));
        Assert.Equal("Record selection on row 2: " + Zero, error.Message);
        Assert.Equal(36, Marked((await PrintAsync(Select(New, "{Crew.Low} <> 0 And {Crew.Units} / {Crew.Low} > 0"))).Text));
        var suppressed = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")), [new("SectionSuppress", "false", Formula: "{Crew.Units} / {Crew.Low} > 0", Syntax: "Crystal")])));
        error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(suppressed));
        Assert.EndsWith(Zero, error.Message);
        Assert.Contains("on row 2", error.Message);
    }

    // A running total skips the failed operand and says so, as it does for any formula that fails.
    [Fact]
    public async Task ARunningTotalOverAFailedDivisionWarns()
    {
        var doc = Open(New.SetScript(new("", "Ratio", "Crystal", "Number", "{Crew.Units} / {Crew.Low}")));
        doc = Place(Open(doc.InsertRunningTotal(new("", "Total", "@Ratio", "Sum"))), "Report footer", "TotalField", "#Total", "Running total", 0);
        var (text, warnings) = await PrintAsync(doc);
        Assert.StartsWith("#Total: print preview cannot compute this running total", Assert.Single(warnings));
        Assert.DoesNotContain("∞", text);
    }

    // Units are 1, 2, 4, 8, 16, 32. A position after the end gives an empty text.
    [Theory]
    [InlineData("Mid(\"abcdef\", {Crew.Units})", "[abcdef] [bcdef] [def] [] [] []")]
    [InlineData("Mid(\"abcdef\", {Crew.Units}, {Crew.Low} + 1)", "[] [b] [de] [] [] []")]
    [InlineData("Mid({Crew.Key}, Len({Crew.Key}))", "[0] [1] [2] [3] [4] [5]")]
    [InlineData("Mid(\"a-bc\", InStr(\"a-bc\", \"-\") + 1)", "[bc] [bc] [bc] [bc] [bc] [bc]")]
    [InlineData("Left(\"abcdef\", {Crew.Low} + 1)", "[] [a] [ab] [] [a] [ab]")]
    [InlineData("Right(\"abcdef\", {Crew.Low} + 1)", "[] [f] [ef] [] [f] [ef]")]
    [InlineData("ToText(InStr({Crew.Units}, \"abcabc\", \"a\"), 0)", "[1] [4] [4] [0] [0] [0]")]
    [InlineData("ToText(InStr(\"abcABC\", \"C\", 1), 0)", "[3] [3] [3] [3] [3] [3]")]
    [InlineData("ToText(InStr(1, \"abcABC\", \"C\"), 0)", "[6] [6] [6] [6] [6] [6]")]
    [InlineData("ToText(InStrRev(\"abcabc\", \"a\", {Crew.Units}), 0)", "[1] [1] [4] [4] [4] [4]")]
    [InlineData("ToText(InStrRev(\"abcabc\", \"a\", -1), 0)", "[4] [4] [4] [4] [4] [4]")]
    public async Task AComputedPositionCutsTheSameTextInBothSyntaxes(string call, string expected)
    {
        string text = $"\"[\" + {call} + \"]\"";
        foreach (var (syntax, formula) in new[] { ("Crystal", text), ("Basic", "Formula = " + text) })
        {
            var print = await PrintAsync(Formula(New, "String", formula, syntax));
            Assert.Empty(print.Warnings);
            Assert.Equal((syntax, expected), (syntax, string.Join(' ', print.Text.Split('\n').Select(line => line.Split(' ')[0]))));
        }
    }

    [Theory]
    [InlineData("Mid(\"abcdef\", {Crew.Units} - 2, 2)", Start)]
    [InlineData("Mid(\"abcdef\", {Crew.Units} / 2)", Start)]
    [InlineData("Mid(\"abcdef\", 0, 2)", Start)]
    [InlineData("Mid(\"abcdef\", {Crew.Units}, {Crew.Low})", Length)]
    [InlineData("Left(\"abcdef\", {Crew.Low})", Length)]
    [InlineData("Left(\"abcdef\", {Crew.Units} / 2)", Length)]
    [InlineData("Right(\"abcdef\", {Crew.Low})", Length)]
    [InlineData("ToText(InStr({Crew.Low}, \"abcabc\", \"a\"), 0)", Start)]
    public async Task APositionThatCrystalRefusesNamesTheFormula(string call, string message)
    {
        foreach (var (syntax, formula) in new[] { ("Crystal", call), ("Basic", "Formula = " + call) })
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Formula(New, "String", formula, syntax)));
            Assert.Equal($"@Answer on row 1: {message}", error.Message);
        }
    }
}
