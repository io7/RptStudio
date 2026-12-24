using System.Text.Json;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// The report engine and the formula engine each read the text of an answer for themselves, and could read two values.
[InvariantCulture]
public sealed class ParameterAnswerTests
{
    // The same parameter in a formula that the formula engine evaluates and in formulas that belong to the read pass and the print pass.
    private static readonly string[] Uses = ["{?P}", "WhileReadingRecords; {?P}", "WhilePrintingRecords; {?P}"];

    private static ReportDocument Report(string type, params (string Type, string Text)[] formulas)
    {
        var doc = Parameter(Open(ReportDocument.CreateFromTable("t", [new("name", TableColumnType.Text)])), new() { Name = "P", Type = type });
        for (int i = 0; i < formulas.Length; i++)
        {
            doc = Open(doc.SetScript(new("", "F" + i, "Crystal", formulas[i].Type, formulas[i].Text)));
            doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Field", "Box" + i, new(i * 3400, 0, 3300, 240)) { Binding = "@F" + i, BindingKind = "Formula" }));
        }
        return doc;
    }

    private static async Task<(string Text, IReadOnlyList<string> Warnings)> Print(ReportDocument doc, object answer, bool child)
    {
        object[] rows = [new Dictionary<string, object> { ["t.name"] = "a" }];
        var answers = new Dictionary<string, object> { ["P"] = answer };
        if (!child) return await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows, parameters = answers }));
        var main = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 600)) { ReportName = "Lines.rpt", Report = doc.SaveDesign(new()) }));
        return await PrintAsync(main.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } },
            subreports = new { Lines = rows }, subreportParameters = new { Lines = answers } }));
    }

    // On a computer in UTC the two readings of a time with Z were the same.
    [Theory]
    [InlineData("DateTime", "2024-03-10T08:30:00Z", "3/10/2024 8:30:00AM")]
    [InlineData("DateTime", "2024-03-10T08:30:00.000Z", "3/10/2024 8:30:00AM")]
    [InlineData("DateTime", "2024-03-10T08:30:00", "3/10/2024 8:30:00AM")]
    [InlineData("DateTime", "2024-03-10T08:30", "3/10/2024 8:30:00AM")]
    [InlineData("Date", "2024-03-10T23:30:00Z", "3/10/2024")]
    [InlineData("Date", "2024-03-10T00:30:00Z", "3/10/2024")]
    [InlineData("Date", "2024-03-10", "3/10/2024")]
    [InlineData("Time", "2024-03-10T08:30:00Z", "8:30:00AM")]
    [InlineData("Time", "08:30:00Z", "8:30:00AM")]
    [InlineData("Time", "08:30:00", "8:30:00AM")]
    public async Task EveryFormulaHasTheTimeAsStated(string type, string answer, string printed)
    {
        var doc = Report(type, Uses.Select(u => (type, u)).ToArray());
        foreach (bool child in new[] { false, true })
        {
            var (text, warnings) = await Print(doc, answer, child);
            Assert.Equal(string.Join(" ", Uses.Select(_ => printed)), text);
            Assert.Empty(warnings);
        }
    }

    // The print has the formats of the computer, and every formula the same ones.
    [Theory]
    [Culture("nb-NO")]
    [InlineData("DateTime", "2024-03-10T08:30:00Z", "10.03.2024 08:30:00")]
    [InlineData("Date", "2024-03-10T23:30:00Z", "10.03.2024")]
    [InlineData("Time", "08:30:00Z", "08:30:00")]
    public Task EveryFormulaHasTheTimeInNorwegianToo(string type, string answer, string printed) => EveryFormulaHasTheTimeAsStated(type, answer, printed);

    // A comma is the decimal point of an answer there.
    [Fact]
    [Culture("nb-NO")]
    public Task AnAnswerInNorwegianIsOneCurrencyToo() => ACurrencyKeepsItsFormatInEveryFormula("1234,5");

    // The first test cannot tell the two readings apart on a computer in UTC. There, only the kind of the time does.
    [Theory]
    [InlineData("2024-03-10T08:30:00Z")]
    [InlineData("2024-03-10T08:30:00")]
    public void ATimeWithZIsNoMoment(string answer)
    {
        var time = Assert.IsType<DateTime>(ParameterAnswer.Read("DateTime", answer));
        Assert.Equal((new DateTime(2024, 3, 10, 8, 30, 0), DateTimeKind.Unspecified), (time, time.Kind));
    }

    // A time with an offset is one moment. It prints in local time, as in the rows of the data.
    [Fact]
    public async Task ATimeWithAnOffsetIsLocalEverywhere()
    {
        string local = DateTimeOffset.Parse("2024-03-10T08:30:00+02:00").LocalDateTime.ToString("M/d/yyyy h:mm:sstt", System.Globalization.CultureInfo.InvariantCulture);
        var doc = Report("DateTime", Uses.Select(u => ("DateTime", u)).ToArray());
        foreach (bool child in new[] { false, true })
            Assert.Equal(string.Join(" ", Uses.Select(_ => local)), (await Print(doc, "2024-03-10T08:30:00+02:00", child)).Text);
    }

    [Theory]
    [InlineData("1234.5")]
    [InlineData("1,234.50")]
    [InlineData(1234.5)]
    public async Task ACurrencyKeepsItsFormatInEveryFormula(object answer)
    {
        var doc = Report("Currency", [("String", "\"\" & {?P}"), ("String", "ToText({?P})"), ("String", "WhileReadingRecords; ToText({?P})")]);
        foreach (bool child in new[] { false, true })
        {
            var (text, warnings) = await Print(doc, answer, child);
            Assert.Equal("$1,234.50 $1,234.50 $1,234.50", text);
            Assert.Empty(warnings);
        }
        doc = Report("Number", [("String", "ToText({?P})"), ("Number", "{?P} * 2")]);
        Assert.Equal("1,234.50 2,469.00", (await Print(doc, answer, false)).Text);
    }

    // The editor's preview of a formula gives the formula engine the row as it is.
    [Theory]
    [InlineData("Currency", "\"1,234.50\"", """{"?P":{"currency":1234.50}}""")]
    [InlineData("Currency", "\"1234.5\"", """{"?P":{"currency":1234.5}}""")]
    [InlineData("Currency", "1234.5", """{"?P":{"currency":1234.5}}""")]
    [InlineData("Number", "\"1234.5\"", """{"?P":1234.5}""")]
    [InlineData("String", "\"1234.5\"", """{"?P":"1234.5"}""")]
    public void AFormulaPreviewReadsTheAnswerByItsType(string type, string answer, string bound)
    {
        using var row = JsonDocument.Parse("{\"?P\":" + answer + "}");
        Assert.Equal(bound, Report(type).Layout.Inputs!.Bind(row.RootElement).GetRawText());
    }

    [Fact]
    public async Task ATextThatIsNoNumberIsNamed()
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(Report("Currency", [("Currency", "{?P}")]), "abc", true));
        Assert.Equal("The preview value for 'P' in 'Lines' must have type Float64.", error.Message);
        // The main report prints it as an empty answer in every formula.
        var (text, warnings) = await Print(Report("Currency", [("String", "ToText({?P})"), ("String", "\"\" & {?P}"), ("String", "WhileReadingRecords; ToText({?P})")]), "abc", false);
        Assert.Equal("$0.00 $0.00 $0.00", text);
        Assert.Contains("'P'", Assert.Single(warnings));
    }
}
