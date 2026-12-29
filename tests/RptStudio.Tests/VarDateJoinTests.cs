using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class VarDateJoinTests
{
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
