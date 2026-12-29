using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;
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

    [Fact]
    public void ACommentInAFunctionArgumentDoesNotEndTheCall()
    {
        var doc = Open(New.SetScript(new("", "Twice", "Crystal", "Auto", "Function (NumberVar x) x * 2") { Kind = "Custom function" }));
        var file = Formula(doc, "Number", "Twice({Crew.Units} // count (units)\r\n + 1)").SaveDesign(new());
        var report = RptParser.Parse(new MemoryStream(file)).Report!;
        PrintStoredReferences.Restore(report, Open(file).Layout, file);
        var expression = report.Fields.OfType<FormulaField>().Single(f => f.Name == "Answer").FormulaText;
        Assert.Null(Assert.Single(FormulaEngine.CheckFormulas([new(expression, false)])).Error);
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
    [InlineData("Chr(65) + (If {Crew.Units}=1 Then Chr(65) Else Chr(67))", "AA")]
    [InlineData("Chr(65) + Chr(66) + (If {Crew.Units}=1 Then Chr(65) Else Chr(67))", "ABA")]
    [InlineData("(If {Crew.Units}>1 Then Chr(65) Else Chr(67)) + Chr(66)", "CB")]
    [InlineData("{Crew.Name} + Chr(45) + (If {Crew.Units} > 1 Then Chr(66) Else \"\")", "Ada-")]
    [InlineData("{Crew.Name} + Chr(45) + (If {Crew.Units} = 1 Then Chr(66) Else \"\")", "Ada-B")]
    [InlineData("{Crew.Name} + Chr(45) + (If {Crew.Units} > 1 Then Chr(66) Else \"abc\")", "Ada-abc")]
    [InlineData("{Crew.Name} + Chr(45) + (If {Crew.Units} > 1 Then Chr(66) & \"\" Else \"\")", "Ada-")]
    [InlineData("{Crew.Name} & Chr(45) & (If {Crew.Units} > 1 Then Chr(66) Else \"\")", "Ada-")]
    public async Task CharacterExpressionsCanBeJoinedByPlus(string expression, string expected)
    {
        var (text, warnings) = await PrintAsync(Formula(New, "String", expression), rows: Rows().Take(1));
        Assert.Empty(warnings);
        Assert.Equal(expected + " K0", text);
    }

    [Theory]
    [InlineData("Global NumberVar n; n := n + {Crew.Units}; n * 2", "Number", "2.00 K0\n6.00 K1\n14.00 K2")]
    [InlineData("Global NumberVar n; n := n + {Crew.Units}; ToText(n,0)", "String", "1 K0\n3 K1\n7 K2")]
    [InlineData("NumberVar n; n := n + {Crew.Units}; ToText(n,0)", "String", "1 K0\n3 K1\n7 K2")]
    [InlineData("Global NumberVar n; n := n + 1; n", "Number", "1.00 K0\n2.00 K1\n3.00 K2")]
    [InlineData("Global NumberVar n; n := n + 1; ToText(n,0)", "String", "1 K0\n2 K1\n3 K2")]
    public async Task ACarriedValueCanBeFormatted(string expression, string type, string expected)
    {
        var (text, warnings) = await PrintAsync(Formula(New, type, expression), rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }

    [Fact]
    public async Task AnUnavailableHeaderValueLeavesTheOtherGlobalsAlone()
    {
        var doc = Formula(New, "String", "WhilePrintingRecords; StringVar s; s := s & {Crew.Key}; s");
        doc = Place(Open(doc.SetScript(new("", "Name", "Crystal", "String", "{Crew.Name}"))), "Details", "NameField", "@Name", "Formula", 2400);
        doc = Place(Open(doc.SetScript(new("", "Top", "Crystal", "String", "Global StringVar h; If h = \"\" Then h := {@Name}; h"))),
            "Page header", "TopField", "@Top", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Contains("Ada K0 K0\nBea K0K1 K1\nCia K0K1K2 K2", text);
        Assert.Contains(warnings, warning => warning.Contains("@Top"));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task HiddenDetailsContributeToTheFooter(bool groups, bool section)
    {
        var doc = groups ? Open(New.InsertGroup(new("", "Crew.Low", "Ascending"))) : New;
        string Band(string band) => doc.Layout.Sections.Single(s => s.Name.StartsWith((groups ? "Group " : "Report ") + band, StringComparison.Ordinal)).Name;
        doc = Place(Open(doc.SetScript(new("", "Reset", "Crystal", "Number", "Global NumberVar x := 0;"))), Band("header"), "ResetField", "@Reset", "Formula", 6000);
        doc = Formula(doc, "Number", "Global NumberVar x; x := x + {Crew.Units};");
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", "Global NumberVar x; x"))), Band("footer"), "TotalField", "@Total", "Formula", 6000);
        int field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "AnswerField").FormatIndex!.Value;
        doc = section ? Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", "true")])))
            : Open(doc.SetObjectFormat(new(new("", field), [new("Suppress", "true")])));
        var (text, warnings) = await PrintAsync(doc);
        if (groups)
        {
            Assert.Contains("9.00", text);
            Assert.Contains("18.00", text);
            Assert.Contains("36.00", text);
        }
        else Assert.Contains("63.00", text);
        Assert.Empty(warnings);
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

    [Theory]
    [InlineData("{@Stamp} - {@Moment} > 1")]
    [InlineData("{@Moment} - {@Stamp} < -1")]
    public async Task SuppressionCanCompareAReadTimeTimestampToACalculatedDate(string rule)
    {
        var doc = Open(New.SetScript(new("", "Moment", "Crystal", "Date", "Date(2026, 1, {Crew.Units})")));
        doc = Open(doc.SetScript(new("", "Stamp", "Crystal", "DateTime", "WhileReadingRecords; DateTime(2026, 1, 2, 12, 0, 0)")));
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "KeyField").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", at), [new("Suppress", Formula: "PageNumber > 0 And " + rule, Syntax: "Crystal")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal("K1\nK2", text);
    }

    [Theory]
    [InlineData("Date", "Date(2026, 1, 1) + {Crew.Units}", "Previous({@Moment}) = Date(2026, 1, 2)", "K0\nK2")]
    [InlineData("Date", "Date(2026, 1, 1) + {Crew.Units}", "Next({@Moment}) = Date(2026, 1, 3)", "K1\nK2")]
    [InlineData("Time", "Time({Crew.Units}, 0, 0)", "Previous({@Moment}) = Time(1, 0, 0)", "K0\nK2")]
    [InlineData("Time", "Time({Crew.Units}, 0, 0)", "Next({@Moment}) = Time(2, 0, 0)", "K1\nK2")]
    [InlineData("Date", "Date(2026, 1, 1) + {Crew.Units}", "PageNumber > 0 And Previous({@Moment}) = Date(2026, 1, 2)", "K0\nK2")]
    [InlineData("Date", "Date(2026, 1, 1) + {Crew.Units}", "PageNumber > 0 And Next({@Moment}) = Date(2026, 1, 3)", "K1\nK2")]
    [InlineData("Date", "Date(2026, 1, {Crew.Units})", "{@Moment} - Previous({@Moment}) > 1", "K0\nK1")]
    [InlineData("Date", "Date(2026, 1, {Crew.Units})", "PageNumber > 0 And {@Moment} - Previous({@Moment}) > 1", "K0\nK1")]
    [InlineData("Time", "Time({Crew.Units}, 0, 0)", "PageNumber > 0 And Previous({@Moment}) = Time(1, 0, 0)", "K0\nK2")]
    [InlineData("Time", "Time({Crew.Units}, 0, 0)", "PageNumber > 0 And Next({@Moment}) = Time(2, 0, 0)", "K1\nK2")]
    [InlineData("Time", "Time({Crew.Units}, 0, 0)", "{@Moment} > Previous({@Moment})", "K0")]
    [InlineData("Time", "Time({Crew.Units}, 0, 0)", "PageNumber > 0 And {@Moment} > Previous({@Moment})", "K0")]
    [InlineData("Time", "Time({Crew.Units}, 0, 0)", "{@Moment} - Previous({@Moment}) = 3600", "K0\nK2")]
    [InlineData("Time", "Time({Crew.Units}, 0, 0)", "PageNumber > 0 And Next({@Moment}) - {@Moment} = 3600", "K1\nK2")]
    [InlineData("Date", "Date(2026, 1, {Crew.Units})", "Next({@Moment}) - {@Moment} > 1", "K0\nK2")]
    [InlineData("Date", "Date(2026, 1, {Crew.Units})", "Next({@Moment}) - Previous({@Moment}) = 3", "K0\nK2")]
    [InlineData("Time", "Time({Crew.Units}, 0, 0)", "PreviousIsNull({@Moment})", "K1\nK2")]
    [InlineData("Date", "Date(2026, 1, {Crew.Units})", "NextIsNull({@Moment})", "K0\nK1")]
    public async Task SuppressionCanReadAnUnplacedTemporalFormula(string type, string expression, string rule, string expected)
    {
        var doc = Open(New.SetScript(new("", "Moment", "Crystal", type, expression)));
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "KeyField").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", at), [new("Suppress", Formula: rule, Syntax: "Crystal")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }
}
