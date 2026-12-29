using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class DateTestAndJoinTests
{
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
