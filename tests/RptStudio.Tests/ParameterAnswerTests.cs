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

    // A formula with WhileReadingRecords, which reads the same formulas or none of them, changes no other use of the answer.
    [Theory]
    [InlineData("Select", "{@Day} >= {?From}", "200 30")]
    [InlineData("Select", "{@InPeriod}", "200 30")]
    [InlineData("Select", "Not {@InPeriod}", "10")]
    [InlineData("Select", "{@Year} = \"2024\"", "10 200 30")]
    [InlineData("Select", "{@Days} > 5", "30")]
    [InlineData("String", "\"since \" & {?From}", "10 since 3/10/2024 200 since 3/10/2024 30 since 3/10/2024")]
    [InlineData("String", "ToText({?From}, \"dd.MM\") & \".\" & {@Year}", "10 10.03.2024 200 10.03.2024 30 10.03.2024")]
    [InlineData("String", "\"d\" & {@Days}", "10 d-9 200 d2 30 d22")]
    [InlineData("Currency", "CCur({@Days})", "10 -Rs9 200 Rs2 30 Rs22")]
    [InlineData("String", "{@Label}", "10 $12.50 200 $12.50 30 $12.50")]
    [InlineData("String", "{@Early}", "10 $12.50 200 $12.50 30 $12.50")]
    [InlineData("Suppress", "{@InPeriod}", "10")]
    public async Task AReadTimeFormulaChangesNoAnswer(string use, string formula, string printed)
    {
        object[] rows = new[] { (10, 3, 1), (200, 3, 12), (30, 4, 1) }.Select(r => new Dictionary<string, object> { ["sales.amount"] = r.Item1, ["sales.month"] = r.Item2, ["sales.day"] = r.Item3 }).ToArray();
        var answers = new { From = "2024-03-10", Price = 12.5 };
        foreach (string? score in new[] { null, "ToText({sales.amount}, 0)", "ToText({@InPeriod}) & {@Year} & ToText({@Days}, 0) & Right({@Label}, 2) & Right({@Early}, 2)" })
        {
            // A formula of the print pass cannot call one with BeforeReadingRecords. It says so.
            if (score == null && formula.Contains("Early")) continue;
            var doc = Open(ReportDocument.CreateFromTable("sales", [new("amount", TableColumnType.Number), new("month", TableColumnType.Number), new("day", TableColumnType.Number)]));
            doc = Parameter(Parameter(doc, new() { Name = "From", Type = "Date" }), new() { Name = "Price", Type = "Currency" });
            foreach (var (name, type, text) in new[] { ("Day", "Date", "Date(2024, {sales.month}, {sales.day})"), ("InPeriod", "Boolean", "{@Day} >= {?From}"), ("Year", "String", "ToText({?From}, \"yyyy\")"),
                ("Days", "Number", "{@Day} - {?From}"), ("Label", "String", "ToText({?Price})"), ("Early", "String", "BeforeReadingRecords; {@Label}") })
                doc = Open(doc.SetScript(new("", name, "Crystal", type, text)));
            doc = Place(doc, "Details", "Amount", "sales.amount", null, 0);
            if (score != null) doc = Place(Open(doc.SetScript(new("", "Score", "Crystal", "String", "WhileReadingRecords; \"<\" & " + score + " & \">\""))), "Details", "ScoreField", "@Score", "Formula", 7000);
            if (use == "Select") doc = Select(doc, formula);
            else if (use == "Suppress") doc = Open(doc.SetObjectFormat(new(new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Amount").FormatIndex!.Value), [new("Suppress", Syntax: "Crystal", Formula: formula)])));
            else doc = Place(Open(doc.SetScript(new("", "Shown", "Crystal", use, formula))), "Details", "ShownField", "@Shown", "Formula", 3000);
            var main = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
            main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 600)) { ReportName = "Lines.rpt", Report = doc.SaveDesign(new()) }));
            foreach (var (report, data) in new (ReportDocument, object)[] { (doc, new { rows, parameters = answers }),
                (main, new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = rows }, subreportParameters = new { Lines = answers } }) })
            {
                var (text, warnings) = await PrintAsync(report.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
                Assert.Equal((score, printed), (score, System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(text, "<[^>]*>", ""), @"\s+", " ").Replace(".00", "").Trim()));
                Assert.Empty(warnings);
            }
        }
    }

    // The read pass keeps a time in a column of dates and times. A selection by it still compares two times.
    [Theory]
    [InlineData("{@At} > Time(8, 0, 0)", "8:30:00AM")]
    [InlineData("{@At} > Time(12, 0, 0)", "")]
    [InlineData("{@At} = {?P}", "8:30:00AM")]
    public async Task ASelectionReadsATimeOfTheReadPass(string selection, string printed)
    {
        var doc = Open(Report("Time").SetScript(new("", "At", "Crystal", "Time", "CTime({?P})")));
        doc = Place(Open(doc.SetScript(new("", "Copy", "Crystal", "Time", "WhileReadingRecords; {@At}"))), "Details", "CopyField", "@Copy", "Formula", 0);
        // In a subreport, the report engine compares the answer itself.
        foreach (bool child in selection.Contains('?') ? new[] { false } : [false, true])
        {
            var (text, warnings) = await Print(Select(doc, selection), "08:30:00", child);
            Assert.Equal(printed, text);
            Assert.Empty(warnings);
        }
    }

    // The subreport gets its own answer when it prints. That of the main report has another shape.
    [Theory]
    [InlineData("String", "x", true)]
    [InlineData("Date", "2024-03-10", false)]
    public async Task AParameterOfTheMainReportWithTheSameNameStopsNothing(string type, string answer, bool list)
    {
        var child = Open(Report(type).SetScript(new("", "Score", "Crystal", type, "WhileReadingRecords; {?P}")));
        child = Place(Place(Open(child.SetScript(new("", "Shown", "Crystal", "String", "If {t.name} <> \"B\" Then \"yes\" Else \"no\""))), "Details", "ShownField", "@Shown", "Formula", 0), "Details", "ScoreField", "@Score", "Formula", 3400);
        var main = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
        main = Parameter(main, new() { Name = "P", Type = type, AllowMultipleValues = list, ValueKind = list ? "Discrete" : "Range" });
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 600)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) }));
        object many = list ? new[] { "a", "b" } : new { lower = "2024-01-01", upper = "2024-12-31" };
        var (text, warnings) = await PrintAsync(main.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, parameters = new { P = many },
            subreports = new { Lines = new[] { new Dictionary<string, object> { ["t.name"] = "a" } } }, subreportParameters = new { Lines = new { P = answer } } }));
        Assert.Equal("yes " + (list ? "x" : "3/10/2024"), text);
        Assert.Empty(warnings);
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
