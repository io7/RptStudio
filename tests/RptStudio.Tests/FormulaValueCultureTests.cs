using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class FormulaValueCultureTests
{
    private static async Task<string> Printed(string formula, string syntax = "Crystal")
    {
        var row = Rows(["05.03.2026"]).First();
        row["Crew.Units"] = 8641.5;
        var (text, warnings) = await PrintAsync(Formula(New, "String", formula, syntax), rows: [row]);
        Assert.Empty(warnings);
        Assert.EndsWith(" K0", text);
        return text[..^3].Replace('\u00a0', ' ').Replace('\u202f', ' ');
    }

    [Theory, Culture("nb-NO")]
    [InlineData("ToText({Crew.Units})", "8 641,50")]
    [InlineData("ToText({Crew.Units}, 2)", "8 641,50")]
    [InlineData("ToText({Crew.Units}, 2, \"_\", \":\")", "8_641:50")]
    [InlineData("CStr({Crew.Units}, 2, \"\")", "8641,50")]
    [InlineData("WhileReadingRecords; ToText({Crew.Units})", "8 641,50")]
    [InlineData("WhilePrintingRecords; ToText({Crew.Units})", "8 641,50")]
    [InlineData("\"A\" & {Crew.Units}", "A8 641,50")]
    [InlineData("WhileReadingRecords; \"A\" & {Crew.Units}", "A8 641,50")]
    [InlineData("\"D\" & Date(2026, 3, 5)", "D05.03.2026")]
    [InlineData("WhileReadingRecords; \"D\" & Date(2026, 3, 5)", "D05.03.2026")]
    [InlineData("WhilePrintingRecords; \"D\" & Date(2026, 3, 5)", "D05.03.2026")]
    [InlineData("WhileReadingRecords; ToText(Date(2026, 3, 5))", "05.03.2026")]
    [InlineData("WhileReadingRecords; ToText(Time(13, 30, 0))", "13:30:00")]
    [InlineData("WhileReadingRecords; ToText(DateTime(2026, 3, 5, 13, 30, 0))", "05.03.2026 13:30:00")]
    [InlineData("WhileReadingRecords; If IsDate({Crew.Name}) Then \"date\" Else \"invalid\"", "date")]
    [InlineData("WhileReadingRecords; ToText(CDate({Crew.Name}), \"yyyy-MM-dd\")", "2026-03-05")]
    [InlineData("WhileReadingRecords; If IsDate(\"31.02.2026\") Then \"date\" Else \"invalid\"", "invalid")]
    public async Task NorwegianConversionsUseTheLocalForm(string formula, string expected) =>
        Assert.Equal(expected, await Printed(formula));

    [Theory, Culture("en-US")]
    [InlineData("\"A\" & {Crew.Units}", "A8,641.50")]
    [InlineData("{Crew.Name} & \" \" & {Crew.Low}", "05.03.2026 -1.00")]
    [InlineData("WhileReadingRecords; \"A\" & {Crew.Units}", "A8,641.50")]
    [InlineData("WhilePrintingRecords; \"A\" & {Crew.Units}", "A8,641.50")]
    public async Task JoiningANumberUsesItsDefaultPlaces(string formula, string expected) =>
        Assert.Equal(expected, await Printed(formula));

    [Theory, Culture("nb-NO")]
    [InlineData("Formula = \"B\" & {Crew.Units}", "B8 641,50")]
    [InlineData("WhileReadingRecords\nFormula = CStr(CDate({Crew.Name}))", "05.03.2026")]
    public async Task BasicUsesTheSameLocalForms(string formula, string expected) =>
        Assert.Equal(expected, await Printed(formula, "Basic"));

    [Theory, Culture("nb-NO")]
    [InlineData("ToText(Sum({Crew.Units}), \"#,##0.00\")", "8 641,50")]
    [InlineData("ToText(Sum({Crew.Units}) * 1, \"#,##0.00\")", "8 641,50")]
    [InlineData("ToText({Crew.Units}, \"#,##0.00\")", "8 641,50")]
    [InlineData("ToText(Sum({@Price}), 2)", "$8,641.50")]
    [InlineData("ToText(Sum({@Price}), 2, \"_\", \":\")", "$8_641:50")]
    [InlineData("ToText({@Price}, 2)", "$8,641.50")]
    [InlineData("\"A\" & {@Price}", "A$8,641.50")]
    [InlineData("WhileReadingRecords; ToText({Crew.Units}, \"#,##0.00\")", "8 641,50")]
    public async Task ATypedAmountOrPictureKeepsItsSeparators(string formula, string expected)
    {
        var row = Rows().First();
        row["Crew.Units"] = 8641.5;
        var doc = Open(New.SetScript(new("", "Price", "Crystal", "Currency", "CCur({Crew.Units})")));
        var (text, warnings) = await PrintAsync(Formula(doc, "String", formula), rows: [row]);
        Assert.Empty(warnings);
        Assert.Equal(expected + " K0", text.Replace('\u00a0', ' ').Replace('\u202f', ' '));
    }

    [Theory, Culture("nb-NO")]
    [InlineData("WhilePrintingRecords; ToText({@Price}, 2)", "CCur(8641.5)", "8,641.50")]
    [InlineData("WhilePrintingRecords; \"A\" & {@Price}", "CCur(8641.5)", "A8641,5")]
    [InlineData("WhilePrintingRecords; ToText({@Price}, 2)", "CCur({Crew.Units})", "8,641.50")]
    [InlineData("WhilePrintingRecords; \"A\" & {@Price}", "CCur({Crew.Units})", "A8641,5")]
    public async Task APriceAtPrintTimeKeepsItsCurrencyFormat(string formula, string source, string expected)
    {
        var row = Rows().First();
        row["Crew.Units"] = 8641.5;
        var doc = Open(New.SetScript(new("", "Price", "Crystal", "Currency", source)));
        var (text, warnings) = await PrintAsync(Formula(doc, "String", formula), rows: [row]);
        Assert.Empty(warnings);
        Assert.Equal(expected + " K0", text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("\"A\" & ({Crew.Units} + 1)", "A8 642,50")]
    [InlineData("\"A\" & Sum({Crew.Units})", "A8 641,50")]
    [InlineData("\"A\" & 1234.5", "A1 234,50")]
    [InlineData("If IsDate({Crew.Name}) Then \"A\" & {Crew.Units} Else \"\"", "A8 641,50")]
    public async Task NumberExpressionsKeepDefaultDecimalsInText(string expression, string expected) =>
        Assert.Equal(expected, await Printed(expression));

    [Theory, Culture("nb-NO")]
    [InlineData(5.5)]
    [InlineData(8641.5)]
    [InlineData(-8641.5)]
    public async Task CurrencyReadsDisplayTextWithoutChangingTheAmount(double amount)
    {
        var row = Rows().First();
        row["Crew.Units"] = amount;
        foreach (string pass in new[] { "", "WhileReadingRecords; ", "WhilePrintingRecords; " })
        {
            string source = pass + "If CDbl(CCur(ToText({Crew.Units}, 2))) = {Crew.Units} Then \"same\" Else \"off\"";
            var (text, warnings) = await PrintAsync(Formula(New, "String", source), rows: [row]);
            Assert.Empty(warnings);
            Assert.Equal("same K0", text);
        }
    }

    [Theory, Culture("en-US")]
    [InlineData("({Crew.Units} & \"\") = \"2.00\"")]
    [InlineData("If IsDate(\"05.03.2026\") Then ({Crew.Units} & \"\") = \"2.00\" Else False")]
    public async Task AJoinedNumberCanHideADetailSection(string condition)
    {
        var doc = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")),
            [new("SectionSuppress", Formula: condition, Syntax: "Crystal")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal("K0\nK2", text);
    }

    [Theory, Culture("nb-NO")]
    [InlineData("05.03.26", true)]
    [InlineData("5. mars 2026", true)]
    [InlineData("05.03.2026", true)]
    [InlineData("31.02.2026", false)]
    public async Task ADateTestBesideANumberKeepsTheReportsDateReader(string name, bool valid)
    {
        var row = Rows([name]).First();
        var doc = Formula(New, "String", "If IsDate({Crew.Name}) Then \"A\" & {Crew.Units} Else \"no\"");
        var (text, warnings) = await PrintAsync(doc, rows: [row]);
        Assert.Empty(warnings);
        Assert.Equal(valid ? "A1,00 K0" : "no K0", text);
    }

    [Fact, Culture("en-US")]
    public async Task AJoinedNumberInSuppressionMatchesTheDisplayedText()
    {
        var doc = New;
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "KeyField").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", at), [new("Suppress", Formula: "({Crew.Units} & \"\") = \"2.00\"", Syntax: "Crystal")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal("K0\nK2", text);
    }

    [Fact, Culture("en-US")]
    public async Task TheReaderAcceptsPeriodsInTheLocalDateOrder() =>
        Assert.Equal("2026-05-03", await Printed("WhileReadingRecords; ToText(CDate({Crew.Name}), \"yyyy-MM-dd\")"));
}
