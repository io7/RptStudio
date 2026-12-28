using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class PrintVariableTotalTests
{
    private const string Count = "WhilePrintingRecords; NumberVar n; n := n + 1; ";
    private const string Sum = "Sum({Crew.Units})";
    private const string Color = "If {@Answer} > 66 Then crRed Else crBlack";

    private static async Task<string> Print(ReportDocument doc, string? rule)
    {
        if (rule != null)
        {
            int field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "AnswerField").FormatIndex!.Value;
            doc = Open(doc.SetObjectFormat(new(new("", field), [new("FontColor", Formula: rule, Syntax: "Crystal")])));
        }
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data());
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var amounts = pdf.GetPage(1).GetWords().Where(w => !w.Text.StartsWith('K')).OrderByDescending(w => w.BoundingBox.Bottom)
            .Select(w => w.Text.Replace(',', '.').Replace('\u2212', '-') + (w.Letters[0].Color.ToRGBValues() is (1, 0, 0) ? "*" : ""));
        return string.Join(" ", amounts);
    }

    [Theory]
    [InlineData(Count + Sum + " + n", null, "64.00 65.00 66.00 67.00 68.00 69.00")]
    [InlineData("NumberVar n; n := n + 1; " + Sum + " + n", null, "64.00 65.00 66.00 67.00 68.00 69.00")]
    [InlineData(Count + Sum + " + n", Color, "64.00 65.00 66.00 67.00* 68.00* 69.00*")]
    [InlineData(Count + "Previous({Crew.Units}) + " + Sum + " + n", Color, "66.00 68.00* 71.00* 76.00* 85.00*")]
    [InlineData(Count + "n + Count({Crew.Name})", Color, "7.00 8.00 9.00 10.00 11.00 12.00")]
    [InlineData("Shared NumberVar n; n := n + 1; n + " + Sum, Color, "64.00 65.00 66.00 67.00* 68.00* 69.00*")]
    [InlineData("WhilePrintingRecords; Local NumberVar v := {Crew.Units}; v + " + Sum, Color, "64.00 65.00 67.00* 71.00* 79.00* 95.00*")]
    public async Task ACounterAdvancesOncePerRowBesideATotal(string formula, string? rule, string expected) =>
        Assert.Equal(expected, await Print(Formula(New, "Number", formula), rule));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGlobalUsedByAnotherFieldKeepsTheCurrencyOfATotal(bool placed)
    {
        var doc = Open(New.SetScript(new("", "Other", "Crystal", "Number", "NumberVar t := 5; {Crew.Units} * t")));
        doc = Place(doc, "Details", "OtherField", "@Other", "Formula", 3000);
        if (placed)
            doc = Place(Open(doc.SetScript(new("", "All", "Crystal", "Number", Sum))), "Details", "AllField", "@All", "Formula", 0);
        doc = Formula(doc, "String", "NumberVar t := 2; ToText(CCur(" + (placed ? "{@All}" : Sum) + ") * t)");
        var text = (await Print(doc, null)).Split(' ');
        Assert.Equal(Enumerable.Repeat("$126.00", 6), text.Where(s => s.StartsWith('$')));
        Assert.Equal(placed ? 6 : 0, text.Count(s => s == "63.00"));
        Assert.Equal(["5.00", "10.00", "20.00", "40.00", "80.00", "160.00"], text.Where(s => !s.StartsWith('$') && s != "63.00"));
    }

    [Fact]
    public async Task ATextThatSetsItsOwnVariableCanGrowBesideAnotherFieldUsingTheName()
    {
        var doc = Open(New.SetScript(new("", "Other", "Crystal", "Number", "NumberVar t := 5; {Crew.Units} * t")));
        doc = Place(doc, "Details", "OtherField", "@Other", "Formula", 3000);
        doc = Formula(doc, "String", "NumberVar t := Sum({Crew.Units}); ToText(t * 2, 0)");
        int field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "AnswerField").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", field), [new("CanGrow", "true")])));
        Assert.Equal("5.00 126 10.00 126 20.00 126 40.00 126 80.00 126 160.00 126", await Print(doc, null));
    }

    [Fact]
    public async Task ASecondFieldCanUseTheTotalAssignedByTheFirst()
    {
        var doc = Open(New.SetScript(new("", "First", "Crystal", "Number", "NumberVar t := Sum({Crew.Units}); t")));
        doc = Place(doc, "Details", "FirstField", "@First", "Formula", 3000);
        doc = Formula(doc, "Number", "NumberVar t; t + {Crew.Units}");
        Assert.Equal("63.00 64.00 63.00 65.00 63.00 67.00 63.00 71.00 63.00 79.00 63.00 95.00", await Print(doc, null));
    }

    [Fact]
    public async Task AnAmountStillHasItsCurrencyBesideASeparateVariableField()
    {
        var doc = Open(New.SetScript(new("", "Rates", "Crystal", "String", "NumberVar Array r := [2, 3]; \"\"")));
        doc = Place(doc, "Details", "RatesField", "@Rates", "Formula", 0);
        doc = Open(doc.SetScript(new("", "Line", "Crystal", "Number", "NumberVar Array r; {Crew.Units} * r[1]")));
        doc = Place(doc, "Details", "LineField", "@Line", "Formula", 3000);
        doc = Formula(doc, "String", "ToText(CCur(Sum({Crew.Units}))) & \"/\" & ToText({@Line}, 0)");
        Assert.Equal("2.00 $63.00/2 4.00 $63.00/4 8.00 $63.00/8 16.00 $63.00/16 32.00 $63.00/32 64.00 $63.00/64", await Print(doc, null));
    }

    [Fact]
    public async Task AnUnavailableSharedFieldBesideAnAmountStillGivesAWarning()
    {
        var doc = Open(New.SetScript(new("", "Line", "Crystal", "Number", "Shared NumberVar s; s")));
        doc = Place(doc, "Details", "LineField", "@Line", "Formula", 3000);
        doc = Formula(doc, "String", "ToText(CCur(Sum({Crew.Units}))) & \"/\" & ToText({@Line}, 0)");
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data());
        Assert.Contains(print.Warnings, warning => warning.Contains("@Answer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACounterReadsATotalAlsoPlacedOnThePage()
    {
        var doc = Place(Open(New.SetScript(new("", "All", "Crystal", "Number", Sum))), "Details", "AllField", "@All", "Formula", 0);
        doc = Formula(doc, "Number", "NumberVar n; n := n + 1; {@All} + n");
        Assert.Equal("63.00 64.00 63.00 65.00 63.00 66.00 63.00 67.00 63.00 68.00 63.00 69.00", await Print(doc, null));
    }

    [Fact]
    public async Task AColorCanReadAnAmountWrittenAsText()
    {
        var doc = Formula(New, "String", "WhilePrintingRecords; Shared NumberVar n; n := n + 1; ToText(CCur(Sum({Crew.Units})) + n)");
        Assert.Equal("$64.00* $65.00* $66.00* $67.00* $68.00* $69.00*", await Print(doc, "If {@Answer} <> \"\" Then crRed Else crBlack"));
    }

    [Fact]
    public async Task AFormulaReadsTheTotalOfAnotherFormula()
    {
        var doc = Open(New.SetScript(new("", "All", "Crystal", "Number", Sum)));
        Assert.Equal("64.00 65.00 66.00 67.00* 68.00* 69.00*", await Print(Formula(doc, "Number", Count + "{@All} + n"), Color));
    }

    [Fact]
    public async Task BasicSeesOneCounterValuePerPrintedRow()
    {
        const string source = "WhilePrintingRecords\nGlobal n As Number\nn = n + 1\nFormula = Sum({Crew.Units}) + n";
        Assert.Equal("64.00 65.00 66.00 67.00* 68.00* 69.00*", await Print(Formula(New, "Number", source, "Basic"), Color));
    }

    [Fact]
    public async Task ACounterAndItsColorSeeOnlyTheSelectedRows()
    {
        var doc = Select(New, "{Crew.Units} >= 8");
        Assert.Equal("57.00 58.00 59.00*", await Print(Formula(doc, "Number", Count + Sum + " + n"),
            "If {@Answer} > 58 Then crRed Else crBlack"));
    }

    [Fact]
    public async Task AGroupTotalUsesTheGroupOfThePrintedRow()
    {
        var doc = Open(New.InsertGroup(new("", "Crew.Low", "Ascending")));
        // Low groups the units as (1, 8), (2, 16), (4, 32).
        var answer = Formula(doc, "Number", Count + "Sum({Crew.Units}, {Crew.Low}) + n");
        Assert.Equal("-1 10.00 11.00 0 21.00* 22.00* 1 41.00* 42.00*", await Print(answer, "If {@Answer} > 20 Then crRed Else crBlack"));
    }

    [Fact]
    public async Task ATotalStillReportsDivisionByZeroBesideAHelperWithItsOwnVariable()
    {
        var doc = Open(New.SetScript(new("", "Other", "Crystal", "Number", "NumberVar t := 5; {Crew.Units} * t")));
        doc = Place(doc, "Details", "OtherField", "@Other", "Formula", 3000);
        doc = Open(doc.SetScript(new("", "Fee", "Crystal", "Number", "NumberVar t := 5; t")));
        doc = Formula(doc, "Number", "Sum({Crew.Units}) / Sum({Crew.Low}) + {@Fee}");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(doc, null));
        Assert.Equal("@Answer: Division by zero.", error.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ATotalStillReportsDivisionByZeroBesideASeparateVariableField(bool counter, bool directive)
    {
        var doc = Open(New.SetScript(new("", "Other", "Crystal", "Number", "NumberVar t := 5; {Crew.Units} * t")));
        doc = Place(doc, "Details", "OtherField", "@Other", "Formula", 3000);
        doc = Open(doc.SetScript(new("", "Fee", "Crystal", "Number", counter ? "NumberVar n; n := n + 1; n" : "NumberVar t := 5; t")));
        doc = Place(doc, "Details", "FeeField", "@Fee", "Formula", 0);
        doc = Formula(doc, "Number", (directive ? "WhilePrintingRecords; " : "") + "{@Fee} + Sum({Crew.Units}) / ({Crew.Units} - 1)");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(doc, null));
        Assert.Equal("@Answer: Division by zero.", error.Message);
    }

    [Fact]
    public async Task AColorDoesNotHideADivisionByZeroInAFieldWithATotal()
    {
        var doc = Formula(New, "Number", Count + Sum + " / (n - 2)");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(doc, Color));
        Assert.Equal("@Answer: Division by zero.", error.Message);
    }

    [Fact]
    public async Task RecordPositionStartsTheCounterWithoutADirective()
    {
        var doc = Formula(New, "Number", "NumberVar n; If OnFirstRecord Then n := 0; n := n + 1; Sum({Crew.Units}) + n");
        Assert.Equal("64.00 65.00 66.00 67.00* 68.00* 69.00*", await Print(doc, Color));
    }

    [Fact]
    public async Task AColorSharesTheCounterWithoutADirective()
    {
        var doc = Formula(New, "Number", "NumberVar n; n := n + 1; Sum({Crew.Units}) + n");
        Assert.Equal("64.00 65.00 66.00 67.00* 68.00* 69.00*", await Print(doc, "NumberVar n; If n > 3 Then crRed Else crBlack"));
    }

    [Fact]
    public async Task ASecondCounterCanReadTheFirst()
    {
        var doc = Open(New.SetScript(new("", "Reset", "Crystal", "String", "WhilePrintingRecords; NumberVar n := 0; \"\"")));
        doc = Place(doc, "Report header", "ResetField", "@Reset", "Formula", 0);
        doc = Open(doc.SetScript(new("", "Increment", "Crystal", "String", "NumberVar n; NumberVar m; n := n + 1; m := n; \"\"")));
        doc = Place(doc, "Details", "Earlier", "@Increment", "Formula", 0);
        var answer = Formula(doc, "Number", "NumberVar m; Sum({Crew.Units}) + m");
        Assert.Equal("64.00 65.00 66.00 67.00 68.00 69.00", await Print(answer, null));
    }

    [Theory]
    [InlineData("Sum( _\n{Crew.Units})")]
    [InlineData("Sum _\n({Crew.Units})")]
    [InlineData("Sum({Crew.Units} _\r\n)")]
    public async Task BasicCanJoinLinesWithinTheTotal(string total)
    {
        string source = "WhilePrintingRecords\nGlobal n As Number\nn = n + 1\nFormula = " + total + " + n";
        Assert.Equal("64.00 65.00 66.00 67.00* 68.00* 69.00*", await Print(Formula(New, "Number", source, "Basic"), Color));
    }

    [Fact]
    public async Task APageBandCannotReadACalculatedTotalAsARowField()
    {
        var doc = Formula(New, "Number", Count + Sum + " + n", section: "Page footer");
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data());
        Assert.Contains(print.Warnings, w => w.Contains("@Answer", StringComparison.Ordinal));
        Assert.DoesNotContain(print.Warnings, w => w.Contains("neighbor", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(null, "64.00 65.00 66.00 67.00 68.00 69.00")]
    [InlineData(Color, "64.00 65.00 66.00 67.00* 68.00* 69.00*")]
    public async Task TheReportHeaderStartsTheCounter(string? color, string expected)
    {
        var doc = Open(New.SetScript(new("", "Reset", "Crystal", "String", "WhilePrintingRecords; NumberVar n := 0; \"Reset\"")));
        doc = Place(doc, "Report header", "ResetField", "@Reset", "Formula", 0);
        var answer = Formula(doc, "Number", "NumberVar n; n := n + 1; Sum({Crew.Units}) + n");
        Assert.Equal("Reset " + expected, await Print(answer, color));
    }

    [Theory]
    [InlineData(null, "64.00 65.00 66.00 67.00 68.00 69.00")]
    [InlineData(Color, "64.00 65.00 66.00 67.00* 68.00* 69.00*")]
    public async Task TheCallerSetsTheTimeForAnUnplacedCounter(string? color, string expected)
    {
        var doc = Open(New.SetScript(new("", "Bump", "Crystal", "Number", "NumberVar n; n := n + 1; n")));
        var answer = Formula(doc, "Number", "WhilePrintingRecords; {@Bump} + Sum({Crew.Units})");
        Assert.Equal(expected, await Print(answer, color));
    }

    [Fact]
    public async Task ARunningTotalHasItsValueAtThePrintedRow()
    {
        var doc = Open(New.InsertRunningTotal(new("", "Run", "Crew.Units", "Sum")));
        Assert.Equal("2.00 5.00 10.00 19.00 36.00 69.00*", await Print(Formula(doc, "Number", Count + "{#Run} + n"), Color));
    }
}
