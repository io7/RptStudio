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
}
