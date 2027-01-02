using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class SummaryDivisionTests
{
    private const string Divide = "Local NumberVar d := Sum({Crew.Low}); 1 / d";
    private const string Error = "@Answer: Division by zero.";

    [Theory]
    [InlineData(Divide, "Number")]
    [InlineData("Local NumberVar d := Sum({Crew.Low}); ToText(1 / d)", "String")]
    [InlineData("Local NumberVar d := Sum({Crew.Low}); 1 / d > 0", "Boolean")]
    [InlineData("Local NumberVar d := Count({Crew.Key}); While d > 0 Do d := d - 1; 1 / d", "Number")]
    [InlineData("Dim d As Number\nd = Sum({Crew.Low})\nFormula = 1 / d", "Number", "Basic")]
    public async Task AZeroDivisorAfterLocalStatementsNamesTheFormula(string formula, string type, string syntax = "Crystal")
    {
        var doc = Formula(New, type, formula, syntax, "Report footer");
        Assert.Equal(Error, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc))).Message);
    }

    [Fact, InvariantCulture]
    public async Task ADetailUsesTheSelectedRecordsForItsDivisor()
    {
        var doc = Formula(New, "Number", Divide);
        Assert.Equal(Error, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc))).Message);
        var result = await PrintAsync(Select(doc, "{Crew.Low} > 0"));
        Assert.Empty(result.Warnings);
        Assert.Equal("0.50 K2\n0.50 K5", result.Text);
    }

    [Theory, InvariantCulture]
    [InlineData("Local NumberVar d := Sum({Crew.Low}); If d = 0 Then 7 Else 1 / d", "7.00")]
    [InlineData("Local NumberVar d := Sum({Crew.Units}); 126 / d", "2.00")]
    [InlineData("Local NumberVar d := Sum({Crew.Low}); If d = 0 Then \"Division by zero.\" Else ToText(1 / d)", "Division by zero.", "String")]
    public async Task ASuccessfulResultPrintsEvenWhenItLooksLikeAnError(string formula, string expected, string type = "Number")
    {
        var result = await PrintAsync(Formula(New, type, formula, section: "Report footer"));
        Assert.Empty(result.Warnings);
        Assert.EndsWith("\n" + expected, result.Text);
    }

    [Theory, InvariantCulture]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheSelectedBranchReadsTheFailingHelper(bool chosen)
    {
        var doc = Open(New.SetScript(new("", "Rate", "Crystal", "Number", Divide)));
        doc = Formula(doc, "Number", $"If Count({{Crew.Key}}) = {(chosen ? 6 : 5)} Then {{@Rate}} Else 7", section: "Report footer");
        if (chosen) Assert.Equal(Error, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc))).Message);
        else
        {
            var result = await PrintAsync(doc);
            Assert.Empty(result.Warnings);
            Assert.EndsWith("\n7.00", result.Text);
        }
    }

    [Fact]
    public async Task ASuppressedSectionSkipsTheDivisionButASuppressedFieldStillRuns()
    {
        var doc = Formula(New, "Number", Divide, section: "Report footer");
        int footer = Section(doc, "Report footer");
        var hidden = Open(doc.SetObjectFormat(new(new("", Section: footer), [new("SectionSuppress", "true")])));
        var result = await PrintAsync(hidden);
        Assert.Empty(result.Warnings);
        Assert.Equal((await PrintAsync(New)).Text, result.Text);

        int field = doc.Layout.Sections[footer].Objects.Single(o => o.Name == "AnswerField").FormatIndex!.Value;
        var suppressed = Open(doc.SetObjectFormat(new(new("", field), [new("Suppress", "true")])));
        Assert.Equal(Error, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(suppressed))).Message);
    }
}
