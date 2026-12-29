using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class FormulaLineBreakTests
{
    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public async Task ASavedLineBreakTakesOnePositionInEachPass(string newline)
    {
        foreach (string directive in new[] { "", "WhilePrintingRecords; NumberVar n := ", "WhileReadingRecords; NumberVar n := " })
        {
            string expression = directive + "Len(\"a" + newline + "b\")" + (directive.Length > 0 ? "; n" : "");
            var (text, warnings) = await PrintAsync(Formula(New, "Number", expression), rows: Rows().Take(1));
            Assert.Empty(warnings);
            Assert.Equal("3.00 K0", text);
        }
    }

    [Fact]
    public async Task DeliberateControlCharactersKeepBothPositions()
    {
        var doc = Formula(New, "Number", "WhilePrintingRecords; NumberVar n := Len(Chr(13) + Chr(10)); n");
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(1));
        Assert.Empty(warnings);
        Assert.Equal("2.00 K0", text);
    }
}
