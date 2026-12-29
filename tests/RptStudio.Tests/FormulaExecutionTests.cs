using Majorsilence.Reporting.Rdl;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class FormulaExecutionTests
{
    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public async Task ALineBreakInAnExpressionIsOneCharacter(string newline)
    {
        string rdl = $"""
            <Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition">
              <Width>3in</Width>
              <Body><Height>1in</Height><ReportItems>
                <Textbox Name="Length"><Value>=Len("a{newline}b")</Value><Height>0.25in</Height><Width>1in</Width></Textbox>
              </ReportItems></Body>
            </Report>
            """;
        using var report = await SubreportCompilation.ParseAsync(rdl, "", [], null);
        await report.RunGetData(new System.Collections.Hashtable());
        using var pages = await report.BuildPages();
        Assert.Equal("3", Assert.Single(pages[0].Cast<PageItem>().OfType<PageText>()).Text);
    }

    [Theory]
    [InlineData("\"Twice(1) is a word\"", "Twice(1) is a word")]
    [InlineData("'Twice(1)' & ToText(Twice(3), 0)", "Twice(1)6")]
    [InlineData("\"Twice(1)\" & \"Twice(2)\"", "Twice(1)Twice(2)")]
    [InlineData("\"A \"\"Twice (1)\"\"\"", "A \"Twice (1)\"")]
    [InlineData("If Sum({Crew.Units}) = 1 Then \"Twice(1)\" Else \"no\"", "Twice(1)")]
    [InlineData("ToText(Twice(4),0) & \"!\"", "8!")]
    public async Task FunctionNamesInTextArePrintedLiterally(string expression, string expected)
    {
        var doc = Open(New.SetScript(new("", "Twice", "Crystal", "Auto", "Function (NumberVar x) x * 2") { Kind = "Custom function" }));
        var (text, warnings) = await PrintAsync(Formula(doc, "String", expression), rows: Rows().Take(1));
        Assert.Empty(warnings);
        Assert.Equal(expected + " K0", text);
    }
}
