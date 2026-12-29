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

    [Theory]
    [InlineData("Chr(65) + Chr(66)", "AB")]
    [InlineData("Chr(65) + Chr(65 + {Crew.Units})", "AB")]
    [InlineData("Chr(65) + Chr(66) + Chr(67)", "ABC")]
    [InlineData("WhilePrintingRecords; Chr(65) + Chr(66)", "AB")]
    [InlineData("WhileReadingRecords; Chr(65) + Chr(66)", "AB")]
    [InlineData("Chr(65) + Chr(66) + ToText({Crew.Units} + 1, 0)", "AB2")]
    [InlineData("Chr(65) + Chr(66) + ToText(Sum({Crew.Units}) + 1, 0)", "AB2")]
    [InlineData("Chr(65) + {Crew.Name} + Chr(66)", "AAdaB")]
    [InlineData("Chr(65 + {Crew.Units}) + Chr(67 - {Crew.Units})", "BB")]
    [InlineData("Chr(65) + (Chr(66) + Chr(67))", "ABC")]
    [InlineData("Chr(65) + Chr(66) + ToText(60 + 7,0)", "AB67")]
    [InlineData("Chr(65) + Chr(66) + \"Chr(67)\"", "ABChr(67)")]
    public async Task CharacterExpressionsCanBeJoinedByPlus(string expression, string expected)
    {
        var (text, warnings) = await PrintAsync(Formula(New, "String", expression), rows: Rows().Take(1));
        Assert.Empty(warnings);
        Assert.Equal(expected + " K0", text);
    }

    [Theory]
    [InlineData("Global ")]
    [InlineData("")]
    [InlineData("WhileReadingRecords; Global ")]
    [InlineData("WhilePrintingRecords; Global ")]
    public async Task AGlobalVariableAccumulatesAcrossRecords(string directive)
    {
        var doc = Formula(New, "Number", directive + "NumberVar n; n := n + {Crew.Units}; n");
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal("1.00 K0\n3.00 K1\n7.00 K2", text);
    }
}
