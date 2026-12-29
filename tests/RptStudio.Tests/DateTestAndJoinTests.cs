using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class DateTestAndJoinTests
{
    [Theory, Culture("nb-NO")]
    [InlineData("Page footer")]
    [InlineData("Page header")]
    public async Task APageConditionCanReadTheOriginalDateTest(string section)
    {
        var doc = Place(New, section, "PageKey", "Crew.Key", null, 0);
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, section)),
            [new("SectionSuppress", Formula: "PageNumber = 1 And IsDate({Crew.Name}) And ({Crew.Units} & \"\") = \"1,00\"", Syntax: "Crystal")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["2026-03-05"]));
        Assert.Empty(warnings);
        Assert.Equal("K0", text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("{@Answer} <> \"no\"")]
    [InlineData("Maximum({@Answer}, {Crew.Low}) <> \"no\"")]
    public async Task GroupSelectionReadsTheOriginalDateExpression(string selection)
    {
        var doc = Open(New.InsertGroup(new("", "Crew.Low", "Ascending")));
        doc = Formula(doc, "String", "If IsDate({Crew.Name}) Then \"A\" & {Crew.Units} Else \"no\"");
        var (text, warnings) = await PrintAsync(Select(doc, selection, "Group selection"), rows: Rows(["2026-03-05", "abc"]));
        Assert.Empty(warnings);
        Assert.Contains("K0", text);
        Assert.DoesNotContain("K1", text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("Previous", "K0\nK1")]
    [InlineData("Next", "K1\nK2")]
    public async Task AMissingNeighborStopsTheSuppressionTest(string neighbor, string expected)
    {
        var doc = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")),
            [new("SectionSuppress", Formula: $"Not IsDate({neighbor}({{Crew.Name}})) Or ({{Crew.Units}} & \"\") = \"4,00\"", Syntax: "Crystal")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows(["2026-03-05", "abc", "2026-03-05"]));
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }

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
