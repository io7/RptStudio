using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// A name with letters outside ASCII, or a formula name with a period, prints as any other name does.
public sealed class NonAsciiNamePrintTests
{
    private static ReportDocument Formula(ReportDocument doc, string name, string type, string text, string syntax = "Crystal") => Open(doc.SetScript(new("", name, syntax, type, text)));

    private static ReportDocument Put(ReportDocument doc, string binding, int left = 1000, string section = "Details") =>
        Place(doc, section, "Placed" + left, binding, binding[0] switch { '@' => "Formula", '#' => "Running total", '?' => "Parameter", _ => null }, left);

    private static ReportDocument Grouped(ReportDocument doc, string on = "sales.city") => Open(doc.InsertGroup(new("", on, "Ascending")));

    private static ReportDocument Format(ReportDocument doc, PropertyEdit edit) => Open(doc.SetObjectFormat(
        new(new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Placed5000").FormatIndex!.Value), [edit])));

    private static ReportDocument Chart(ReportDocument doc, string by, params string[] values) => Open(doc.InsertControl(
        new("", Section(doc, "Report header"), "Chart", "Ch", new(0, 0, 5760, 2880)) { Chart = new("Bar", by, values.Select(v => new NewChartValue(v)).ToArray()) }));

    // One use of a number column x and a text column t, which nothing else in the report shows.
    private static ReportDocument Use(string use, ReportDocument doc, string x, string t)
    {
        var other = Put(doc, "sales.other", 5000);
        return use switch
        {
            "details" => Put(Put(doc, x), t, 3000),
            "formula" => Put(Formula(doc, "Calc", "Number", $"{{{x}}} * 2"), "@Calc"),
            "text formula" => Put(Formula(doc, "Calc", "String", $"UpperCase({{{t}}}) + \"!\""), "@Calc"),
            "condition" => Put(Formula(doc, "Calc", "String", $"If {{{x}}} > 15 Then \"big\" Else \"small\""), "@Calc"),
            "nested formula" => Put(Formula(Formula(doc, "Inner", "Number", $"{{{x}}} + 1"), "Calc", "Number", "{@Inner} * 2"), "@Calc"),
            "Basic formula" => Put(Formula(doc, "Calc", "Number", $"Formula = {{{x}}} * 2", "Basic"), "@Calc"),
            "print-time formula" => Put(Formula(doc, "Calc", "Number", $"WhilePrintingRecords; NumberVar n; n := n + {{{x}}}; n"), "@Calc"),
            "previous record" => Put(Formula(other, "Calc", "Number", $"If OnFirstRecord Then 0 Else Previous({{{x}}})"), "@Calc"),
            "sum in a formula" => Put(Formula(other, "Calc", "Number", $"Sum({{{x}}})"), "@Calc", 1000, "Report footer"),
            "sum" => Open(Grouped(doc).InsertGroupSummary(new(":g0", x, "Sum"))),
            "percentage" => Open(Grouped(doc).InsertGroupSummary(new(":g0", x, "Sum", PercentageOf: "Report"))),
            "group" => Grouped(other, x),
            "text group" => Grouped(other, t),
            "running total" => Put(Open(doc.InsertRunningTotal(new("", "Run", x, "Sum"))), "#Run"),
            "running total condition" => Put(Open(doc.InsertRunningTotal(new("", "Run", "sales.other", "Sum", Evaluate: new() { Formula = $"{{{x}}} > 15", Syntax = "Crystal" }))), "#Run"),
            "record selection" => Select(other, $"{{{x}}} > 15 And {{{t}}} = \"east\""),
            "group selection" => Select(Grouped(other), $"Sum({{{x}}}, {{sales.city}}) > 100", "Group selection"),
            "suppress" => Format(other, new("Suppress", Syntax: "Crystal", Formula: $"{{{x}}} > 15")),
            "decimals" => Format(other, new("DecimalPlaces", Syntax: "Crystal", Formula: $"If {{{x}}} > 15 Then 0 Else 3")),
            "section" => Open(other.SetObjectFormat(new(new("", Section: Section(other, "Details")), [new("SectionSuppress", "false", Formula: $"{{{x}}} > 15", Syntax: "Crystal")]))),
            "cross-tab" => Open(doc.InsertCrossTab(new("", Section(doc, "Report header"), "Grid", 0, 0, ["sales.city"], ["sales.other"], x))),
            "subreport" => Open(doc.InsertControl(new("", Section(doc, "Report footer"), "Subreport", "Lines", new(0, 0, 9000, 600))
                { ReportName = "Lines.rpt", Report = Put(Formula(doc, "Calc", "Number", $"{{{x}}} * 2"), "@Calc").SaveDesign(new()) })),
            _ => throw new ArgumentException(use)
        };
    }

    private static ReportDocument Sales(string number, string text) => Open(ReportDocument.CreateFromTable("sales",
        [new("city", TableColumnType.Text), new(number, TableColumnType.Number), new(text, TableColumnType.Text), new("other", TableColumnType.Number)]));

    private static async Task<string> Print(ReportDocument doc, string number, string text, object? parameters = null)
    {
        var rows = new[] { ("Oslo", 10, "east", 1), ("Oslo", 30, "west", 2), ("Voss", 200, "east", 4) }.Select(r => new Dictionary<string, object>
            { ["sales.city"] = r.Item1, ["sales." + number] = r.Item2, ["sales." + text] = r.Item3, ["sales.other"] = r.Item4 }).ToArray();
        object data = doc.Layout.Subreports.Count > 0 ? new { rows, subreports = new { Lines = rows } } : new { rows, parameters = parameters ?? new { } };
        var (print, warnings) = await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
        Assert.Empty(warnings);
        return Regex.Replace(print, @"\s+", " ").Trim();
    }

    [Theory]
    [InlineData("details", "10.00 east 30.00 west 200.00 east")]
    [InlineData("formula", "20.00 60.00 400.00")]
    [InlineData("text formula", "EAST! WEST! EAST!")]
    [InlineData("condition", "small big big")]
    [InlineData("nested formula", "22.00 62.00 402.00")]
    [InlineData("Basic formula", "20.00 60.00 400.00")]
    [InlineData("print-time formula", "10.00 40.00 240.00")]
    [InlineData("previous record", "0.00 1.00 10.00 2.00 30.00 4.00")]
    [InlineData("sum in a formula", "1.00 2.00 4.00 240.00")]
    [InlineData("sum", "Oslo 40.00 Voss 200.00")]
    [InlineData("percentage", "Oslo 16.67% Voss 83.33%")]
    [InlineData("group", "10 1.00 30 2.00 200 4.00")]
    [InlineData("text group", "east 1.00 4.00 west 2.00")]
    [InlineData("running total", "10.00 40.00 240.00")]
    [InlineData("running total condition", "2.00 6.00")]
    [InlineData("record selection", "4.00")]
    [InlineData("group selection", "Voss 4.00")]
    [InlineData("suppress", "1.00")]
    [InlineData("decimals", "1.000 2 4")]
    [InlineData("section", "1.00")]
    [InlineData("cross-tab", "1.00 2.00 4.00 Total Oslo 10.00 30.00 0.00 40.00 Voss 0.00 0.00 200.00 200.00 Total 10.00 30.00 200.00 240.00")]
    [InlineData("subreport", "20.00 60.00 400.00")]
    public async Task AColumnPrintsInEveryUse(string use, string expected)
    {
        foreach (var (number, text) in new[] { ("amount", "area"), ("beløp", "Første område"), ("金额 kr", "Straße") })
            Assert.Equal((number, expected), (number, await Print(Use(use, Sales(number, text), "sales." + number, "sales." + text), number, text)));
    }

    [Theory]
    [InlineData("Beløp")]
    [InlineData("金额")]
    [InlineData("Avg. price")]
    [InlineData("Sum.other")]
    public async Task AFormulaPrintsUnderItsName(string name)
    {
        ReportDocument Money(string formula) => Put(Put(Formula(Sales("amount", "area"), formula, "Currency", "CCur({sales.other} * 1000)"), "@" + formula), "sales.other", 5000);
        var doc = Money(name);
        // The currency format too, which the parser chooses by the type of the field.
        string expected = await Print(Money("Price"), "amount", "area");
        Assert.Contains("1,000.00 1.00 ", expected);
        Assert.Equal(expected, await Print(doc, "amount", "area"));
        Assert.Equal("{@" + name + "}", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Placed1000").Text);
        doc = Put(Formula(Sales("amount", "area"), name, "Number", "WhilePrintingRecords; NumberVar n; n := n + {sales.other}; n"), "@" + name);
        Assert.Equal("1.00 3.00 7.00", await Print(doc, "amount", "area"));
    }

    // The text that spells a letter for the parser can be part of a name too.
    [Fact]
    public async Task ANameThatLooksSpelledKeepsItsValue()
    {
        var doc = Put(Formula(Sales("amount", "area"), "Beløp", "Number", "{sales.other} * 10"), "@Beløp");
        doc = Put(Formula(doc, "Price~0041~", "Number", "{sales.other} * 100"), "@Price~0041~", 5000);
        Assert.Equal("10.00 100.00 20.00 200.00 40.00 400.00", await Print(Formula(doc, "PriceA", "Number", "7"), "amount", "area"));
        // A column is read as before, also where the parser reads the section again for a formula.
        foreach (string name in new[] { "Price~0041~", "Price~00F8~" })
            Assert.Equal("10.00 10.00 30.00 20.00 200.00 40.00", await Print(Put(Put(Formula(Sales(name, "area"), "Beløp", "Number", "{sales.other} * 10"), "sales." + name), "@Beløp", 5000), name, "area"));
    }

    [Fact]
    public async Task AParameterPrintsUnderItsName()
    {
        var doc = Put(Parameter(Sales("amount", "area"), new() { Name = "Måned", Type = "Number" }), "?Måned");
        Assert.Equal("7.00 7.00 7.00", await Print(doc, "amount", "area", new Dictionary<string, object> { ["Måned"] = 7 }));
    }

    [Fact]
    public async Task AChartShowsTheColumn()
    {
        foreach (var (number, text) in new[] { ("amount", "area"), ("beløp", "område"), ("金额", "地区") })
        {
            Assert.Matches(@"\b200\b.*\bOslo Voss\b", await Print(Chart(Sales(number, text), "sales.city", "sales." + number), number, text));
            Assert.Matches(@"\beast west\b", await Print(Chart(Sales(number, text), "sales." + text, "sales.other"), number, text));
            Assert.Matches(@"\b200\b.*\bOslo Voss\b", await Print(Chart(Sales(number, text), "sales.city", "sales.other", "sales." + number), number, text));
        }
    }

    // Reports that Crystal saved, with charts over groups and records, sums of formulas, cross-tabs, linked tables and subreports.
    [Theory]
    [InlineData("CarrierScorecard.rpt", "FormulaScorecards.json")]
    [InlineData("TransitTime.rpt", "TransitShipments.json")]
    [InlineData("CustomerStatement.rpt", "StatementFields.json")]
    [InlineData("ProductCatalog.rpt", "LinkedProducts.json")]
    [InlineData("SummaryFunctions.rpt", "TransitShipments.json")]
    [InlineData("ledger/Ledger.rpt", "ledger/LedgerRowsReversed.json")]
    public async Task AStoredReportPrintsTheSameWithOtherLetters(string report, string data)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, report));
        string json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, data));
        var renamed = new RenamedReport(file);
        Assert.True(renamed.Names > 5);
        var (before, warned) = await PrintAsync(file, JsonDocument.Parse(json).RootElement);
        var (after, warnedToo) = await PrintAsync(renamed.File, renamed.Data(json));
        Assert.Equal(Numbers(before), Numbers(after));
        Assert.Equal(warned.Count, warnedToo.Count);
        static string Numbers(string text) => string.Join(" ", text.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Any(char.IsDigit)));
    }

    // The value of a chart over a group is the first of its record. With that one unread, the parser showed the next.
    [Fact]
    public void TheParserGetsBackWhatItLeftOut()
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CarrierScorecard.rpt"));
        var (plain, _) = Parse(file);
        var (renamed, records) = Parse(new RenamedReport(file).File);
        var charts = renamed.Sections.SelectMany(s => s.Objects).OfType<ChartObject>().Count();
        Assert.NotEmpty(RptParser.RestoreReferences(renamed, records));
        Assert.Equal(plain.Sections.Select(s => s.Objects.Count), renamed.Sections.Select(s => s.Objects.Count));
        Assert.Equal(Describe(plain), Describe(renamed));
        Assert.True(charts <= plain.Sections.SelectMany(s => s.Objects).OfType<ChartObject>().Count());
        Assert.Empty(RptParser.RestoreReferences(plain, Parse(file).Records));

        static (Majorsilence.Crystal.Model.ReportDefinition Report, List<Majorsilence.Crystal.Parser.Chunks.TslvRecord> Records) Parse(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            var parsed = RptParser.Parse(stream);
            return (parsed.Report!, parsed.RawChunks);
        }
        static string[] Describe(Majorsilence.Crystal.Model.ReportDefinition report) => report.Sections.SelectMany(s => s.Objects).Select(o => o switch
        {
            FieldObject f => $"{f.Name} {f.SummaryFunction} {f.Format.FormatString} {f.Format.HAlign} {f.SuppressFormula != null}",
            ChartObject c => $"{c.Name} {c.Kind} {c.SeriesFunction} {c.CategoryFields.Count} {c.SeriesField.Length}",
            CrossTabObject g => $"{g.Name} {g.Cells.Count} {g.RowGroupFields.Count} {g.ColumnGroupFields.Count}",
            _ => o.GetType().Name + " " + o.Name
        }).Order(StringComparer.Ordinal).ToArray();
    }
}
