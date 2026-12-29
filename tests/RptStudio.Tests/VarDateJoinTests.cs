using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class VarDateJoinTests
{
    [Theory, Culture("nb-NO")]
    [InlineData("If IsDate({Crew.Name}) And ({Crew.Units} & \"\") = \"1,00\" Then Formula = Formula + 1")]
    [InlineData("If IsDate({Crew.Name}) And ({Crew.Units} & \"\") = \"1,00\" Then Formula = 1")]
    public async Task ADateTestWithANumberResultKeepsTheBasicDefault(string expression)
    {
        var doc = Formula(New, "Number", expression, "Basic");
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["2026-03-05", "abc"]));
        Assert.Empty(warnings);
        Assert.Equal("1.00 K0\n0.00 K1", text);
    }

    [Fact, Culture("nb-NO")]
    public async Task ABasicDateTestBesideATextJoinKeepsItsComparison()
    {
        const string formula = "WhilePrintingRecords\nSelect Case Int({Crew.Units})\nCase Is < 2.4\nFormula = \"low\"\nCase Else\nIf IsDate({Crew.Name}) Then Formula = \"Due \" & {Crew.Name} Else Formula = \"-\"\nEnd Select";
        var (text, warnings) = await PrintAsync(Formula(New, "String", formula, "Basic"), rows: Rows(["abc", "2026-03-05", "2026-03-05"]));
        Assert.Empty(warnings);
        Assert.Equal("low K0\nlow K1\nDue 2026-03-05 K2", text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("Formula = {Crew.Name}\nFormula = IIf(IsDate(Formula), \"A\" & {Crew.Units}, \"no\")")]
    [InlineData("Formula = IIf(IsDate({Crew.Name}(1 To 10)), \"A\" & {Crew.Units}, \"no\")")]
    public async Task ABasicTestUsesTheValueFromItsScript(string expression)
    {
        var doc = Formula(New, "String", expression, "Basic");
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["2026-03-05", "abc"]));
        Assert.Empty(warnings);
        Assert.Equal("A1,00 K0\nno K1", text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("Formula")]
    [InlineData("s")]
    public async Task APrintTimeBasicTestUsesTheValueFromItsScript(string name)
    {
        var doc = Formula(New, "String", $"WhilePrintingRecords\n{name} = Split({{Crew.Name}}, \";\")(1)\nIf IsDate({name}) Then Formula = \"Due \" & {name} Else Formula = \"-\"", "Basic");
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["2026-03-05;A", "abc;B"]));
        Assert.Empty(warnings);
        Assert.Equal("Due 2026-03-05 K0\n- K1", text);
    }

    [Fact, Culture("nb-NO")]
    public async Task ABasicDateTestCanReadThePreviousResult()
    {
        var doc = Formula(New, "String", "Formula = {Crew.Name}\nIf IsDate(Formula) Then Formula = Formula & \" / \" & {Crew.Units}", "Basic");
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["2026-03-05", "abc"]));
        Assert.Empty(warnings);
        Assert.Equal("2026-03-05 / 1,00 K0\nabc K1", text);
    }

    [Fact, Culture("nb-NO")]
    public async Task ABasicDateTestCanReadASubstring()
    {
        var doc = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")),
            [new("SectionSuppress", Formula: "Formula = IsDate({Crew.Name}(1 To 10)) And ({Crew.Units} & \"\") = \"1,00\"", Syntax: "Basic")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["2026-03-05 extra", "2026-03-05 more"]));
        Assert.Empty(warnings);
        Assert.Equal("K1", text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("Local StringVar s := {Crew.Name}; If IsDate(s) Then \"A\" & {Crew.Units} Else \"no\"")]
    [InlineData("StringVar s := {Crew.Name}; If IsDate(s) Then \"A\" & {Crew.Units} Else \"no\"")]
    [InlineData("Dim s As String\ns = {Crew.Name}\nFormula = IIf(IsDate(s), \"A\" & {Crew.Units}, \"no\")", "Basic")]
    public async Task ADateTestCanReadALocalVariable(string expression, string syntax = "Crystal")
    {
        var doc = Formula(New, "String", expression, syntax);
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["2026-03-05", "abc", "05.03.26"]));
        Assert.Empty(warnings);
        // Scripts with declarations keep the converter's existing number format.
        Assert.Equal("A1 K0\nno K1\nA4 K2", text);
    }

    [Fact, Culture("nb-NO")]
    public async Task ADateTestInsideATextJoinCanReadItsOwnVariable()
    {
        var doc = Formula(New, "String", "WhilePrintingRecords; Local StringVar s := Split({Crew.Name}, \";\")[1]; If IsDate(s) Then \"Due \" & s Else \"-\"");
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["2026-03-05;A", "abc;B"]));
        Assert.Empty(warnings);
        Assert.Equal("Due 2026-03-05 K0\n- K1", text);
    }
}
