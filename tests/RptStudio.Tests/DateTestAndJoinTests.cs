using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class DateTestAndJoinTests
{
    [Theory, Culture("en-US")]
    [InlineData("WhileReadingRecords")]
    [InlineData("WhilePrintingRecords")]
    public async Task JoiningAnUnsetDateLeavesTheFormulaBlank(string phase)
    {
        var doc = Formula(New, "String", phase + "; DateVar d; \"Last \" & d");
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["row"]));
        Assert.Empty(warnings);
        Assert.Equal("K0", text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("If {Crew.Units} = 1 And IsDate({Crew.Name}) Then \"A\" & {Crew.Units} Else \"no\"", "K0")]
    [InlineData("If {Crew.Units} = 2 And IsDate({Crew.Name}) Then \"A\" & {Crew.Units} Else \"no\"", "no K0")]
    [InlineData("If {Crew.Name} <> \"\" And IsDate({Crew.Name}) Then \"A\" & {Crew.Units} Else \"no\"", "no K0")]
    [InlineData("If {Crew.Name} = \"\" Then \"empty\" Else If IsDate({Crew.Name}) Then \"A\" & {Crew.Units} Else \"no\"", "empty K0")]
    [InlineData("If IsDate({Crew.Name}) Then \"A\" & ({Crew.Units} % 10) Else \"no\"", "K0")]
    public async Task TheDateTestReadsANullOnlyWhenReached(string expression, string expected)
    {
        var (text, warnings) = await PrintAsync(Formula(New, "String", expression), rows: Rows([null]));
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }

    [Fact, Culture("nb-NO")]
    public async Task AReachedNullStopsTheSuppressionTest()
    {
        var doc = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")),
            [new("SectionSuppress", Formula: "({Crew.Units} & \"\") = \"4,00\" Or Not IsDate({Crew.Name})", Syntax: "Crystal")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows([null]));
        Assert.Empty(warnings);
        Assert.Equal("K0", text);
    }

    [Fact, Culture("nb-NO")]
    public async Task AFilterCanMatchTheOtherPartWhenTheDateIsEmpty()
    {
        var doc = Select(New, "({Crew.Name} <> \"\" And IsDate({Crew.Name})) Or ({Crew.Units} & \"\") = \"2,00\"");
        var (text, warnings) = await PrintAsync(doc, rows: Rows([null, null]));
        Assert.Empty(warnings);
        Assert.Equal("K1", text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("Not IsNull({Crew.Name}) And IsDate({Crew.Name})", "no K0")]
    [InlineData("IsDate({Crew.Name})", "K0")]
    [InlineData("IsDate(Trim({Crew.Name}))", "K0")]
    public async Task ADateTestBesideAJoinedNumberStillRespectsNulls(string test, string expected)
    {
        var doc = Formula(New, "String", $"If {test} Then \"A\" & {{Crew.Units}} Else \"no\"");
        var (text, warnings) = await PrintAsync(doc, rows: Rows([null]));
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("IsDate(Trim({Crew.Name}))", " 5. mars 2026 ")]
    [InlineData("IsDateTime({Crew.Name})", "05.03.26 13:30")]
    [InlineData("IsDate({Crew.Name})", "05.03.26")]
    public async Task AJoinedNumberKeepsTheDateTest(string test, string sample)
    {
        var doc = Formula(New, "String", $"If {test} Then \"A\" & {{Crew.Units}} Else \"no\"");
        var (text, warnings) = await PrintAsync(doc, rows: Rows([sample, "abc"]));
        Assert.Empty(warnings);
        Assert.Equal("A1,00 K0\nno K1", text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("IsDate({Crew.Name})")]
    [InlineData("IsDate(Trim({Crew.Name}))")]
    [InlineData("IsDateTime({Crew.Name})")]
    public async Task AJoinedNumberKeepsTheDateTestInSuppression(string test)
    {
        var doc = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")),
            [new("SectionSuppress", Formula: $"Not {test} Or ({{Crew.Units}} & \"\") = \"4,00\"", Syntax: "Crystal")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["5. mars 2026", "abc", "05.03.26", "05.03.26 13:30"]));
        Assert.Empty(warnings);
        Assert.Equal("K0\nK3", text);
    }
}
