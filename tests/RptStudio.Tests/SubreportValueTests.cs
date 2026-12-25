using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// The main report prints two records, and the subreport four lines under each: Oslo 10, Rome 40, Oslo 5 and Bergen 200.
// Both reports have the parameters Word and Limit. The main report's answers are Oslo and 1. A subreport on its own gets
// Rome and 15 from the preview data. A linked one gets Oslo and 1 from the first record, and Rome and 15 from the second.
// No SP40 print on file has a subreport that shares a parameter name with its main report (unmeasured).
public sealed class SubreportValueTests
{
    private static readonly (string City, object? Amount)[] Lines = [("Oslo", 10), ("Rome", 40), ("Oslo", 5), ("Bergen", 200)];
    private static readonly object Home = new { Word = "Oslo", Limit = 1 };
    private static readonly object Own = new { Word = "Rome", Limit = 15 };

    private static ReportDocument Child(params (string Name, string Type, string Text)[] formulas)
    {
        var doc = Table("line");
        foreach (var (name, type, text) in formulas) doc = Open(doc.SetScript(new("", name, "Crystal", type, text)));
        return Place(Place(doc, "Details", "City", "line.city", null, 0), "Details", "Amount", "line.amount", null, 2000);
    }

    private static ReportDocument Table(string name, bool list = false)
    {
        var doc = Open(ReportDocument.CreateFromTable(name, [new("city", TableColumnType.Text), new("amount", TableColumnType.Number), new("word", TableColumnType.Text)]));
        return Parameter(Parameter(doc, new() { Name = "Word", Type = "String", AllowMultipleValues = list }), new() { Name = "Limit", Type = "Number" });
    }

    private static ReportDocument Format(ReportDocument doc, string name, string property, string rule) =>
        Open(doc.SetObjectFormat(new(new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value), [new(property, Formula: rule, Syntax: "Crystal")])));

    private static ReportDocument Band(ReportDocument doc, string section, string property, string rule, string syntax = "Crystal") =>
        Open(doc.SetObjectFormat(new(new("", Section: Section(doc, section)), [new(property, Formula: rule, Syntax: syntax)])));

    private static ReportDocument Groups(ReportDocument doc, string field) => Open(doc.InsertGroup(new("", field, "Ascending", "line.amount")));

    private static async Task<PrintedReport> Print(ReportDocument child, string place, (string City, object? Amount)[]? lines = null, bool list = false, bool answered = true, object? own = null)
    {
        var main = Place(Table("main", list), "Details", "Name", "main.city", null, 0);
        string[] names = place.StartsWith("twice", StringComparison.Ordinal) ? ["First", "Second"] : ["First"];
        byte[] stored = child.SaveDesign(new());
        for (int i = 0; i < names.Length; i++)
        {
            int details = Section(main, "Details");
            main = Open(main.InsertControl(new("", details, "Subreport", names[i], new(0, 300 + 700 * i, 11000, 600)) { ReportName = "Lines", Report = stored }));
            if (!place.EndsWith("linked", StringComparison.Ordinal)) continue;
            string id = main.Layout.Sections[details].Objects.Single(o => o.Name == names[i]).Id;
            main = Open(main.SetSubreportLink(new(id, "Word", "main.word", "Add")));
            main = Open(main.SetSubreportLink(new(id, "Limit", "main.amount", "Add")));
        }
        byte[] file = main.SaveDesign(new());
        if (names.Length == 2 && !place.EndsWith("linked", StringComparison.Ordinal)) file = CrossTabFormulaTests.ShareSubreport(file);
        var rows = (lines ?? Lines).Select(r => new Dictionary<string, object?> { ["line.city"] = r.City, ["line.amount"] = r.Amount, ["line.word"] = "w" }).ToArray();
        var data = new Dictionary<string, object?>
        {
            ["rows"] = new[] { ("Alpha", 1, "Oslo"), ("Beta", 15, "Rome") }.Select(r => new Dictionary<string, object> { ["main.city"] = r.Item1, ["main.amount"] = r.Item2, ["main.word"] = r.Item3 }),
            // Two stored subreports with one name take their rows by number.
            ["subreports"] = (place == "twice linked" ? new[] { "/1", "/2" } : ["Lines"]).ToDictionary(key => key, _ => rows)
        };
        if (answered) data["parameters"] = list ? new { Word = new[] { "Oslo", "Bergen" }, Limit = 1 } : Home;
        if (own != null && !place.EndsWith("linked", StringComparison.Ordinal)) data["subreportParameters"] = new Dictionary<string, object> { ["Lines"] = own };
        return await PrintedReport.RenderAsync(file, JsonSerializer.SerializeToElement(data));
    }

    // The words of the print in reading order, with a mark for each red one.
    private static string Text(PrintedReport print)
    {
        using var pdf = PdfDocument.Open(print.Pdf);
        return string.Join(" | ", pdf.GetPages().Select(page => string.Join(" ", page.GetWords().Where(w => !decimal.TryParse(w.Text, out _))
            .OrderByDescending(w => Math.Round(w.Letters[0].StartBaseLine.Y)).ThenBy(w => w.BoundingBox.Left)
            .Select(w => w.Text + (w.Letters[0].Color.ToRGBValues() is (1, 0, 0) ? "*" : "")))));
    }

    // R or Y for each filled band, from the top of the first page to the end of the last.
    private static string Fills(PrintedReport print)
    {
        using var pdf = PdfDocument.Open(print.Pdf);
        return string.Concat(pdf.GetPages().SelectMany(page => page.Paths.Where(p => p.IsFilled && p.GetBoundingRectangle() != null)
            .Select(p => (Color: p.FillColor!.ToRGBValues(), Top: Math.Round(p.GetBoundingRectangle()!.Value.Top)))
            .Where(p => p.Color is (1, 0, 0) or (1, 1, 0)).Distinct().OrderByDescending(p => p.Top).Select(p => p.Color is (1, 0, 0) ? "R" : "Y")));
    }

    [Theory]
    [InlineData("alone", false, "Alpha Oslo Rome* Oslo Bergen Beta Oslo Rome* Oslo Bergen")]
    [InlineData("alone", true, "Alpha Oslo Rome* Oslo Bergen Beta Oslo Rome* Oslo Bergen")]
    [InlineData("linked", false, "Alpha Oslo* Rome Oslo* Bergen Beta Oslo Rome* Oslo Bergen")]
    [InlineData("linked", true, "Alpha Oslo* Rome Oslo* Bergen Beta Oslo Rome* Oslo Bergen")]
    public async Task AColorReadsTheParameterOfItsOwnReport(string place, bool list, string expected)
    {
        var child = Format(Child(), "City", "FontColor", "If {line.city} = {?Word} Then crRed Else crBlue");
        Assert.Equal(expected, Text(await Print(child, place, list: list, own: Own)));
        // The main report need not have the parameter's answer.
        Assert.Equal(expected, Text(await Print(child, place, answered: false, own: Own)));
        var named = Format(Child(("Is", "Boolean", "{line.city} = {?Word}")), "City", "FontColor", "If {@Is} Then crRed Else crBlue");
        Assert.Equal(expected, Text(await Print(named, place, list: list, own: Own)));
    }

    // Without a link or a value of its own, the subreport still has the answer of the main report.
    [Fact]
    public async Task AParameterWithoutAValueOfItsOwnHasTheMainReportsAnswer()
    {
        var child = Format(Child(), "City", "FontColor", "If {line.city} = {?Word} Then crRed Else crBlue");
        Assert.Equal("Alpha Oslo* Rome Oslo* Bergen Beta Oslo* Rome Oslo* Bergen", Text(await Print(child, "alone")));
    }

    [Theory]
    [InlineData("alone", "Alpha Oslo Oslo Bergen Beta Oslo Oslo Bergen")]
    [InlineData("linked", "Alpha Rome Bergen Beta Oslo Oslo Bergen")]
    [InlineData("twice linked", "Alpha Rome Rome Bergen Bergen Beta Oslo Oslo Oslo Oslo Bergen Bergen")]
    public async Task ASuppressionReadsTheParameterOfItsOwnReport(string place, string expected)
    {
        foreach (var child in new[]
        {
            Format(Child(), "City", "Suppress", "{line.city} = {?Word}"),
            Band(Child(), "Details", "SectionSuppress", "Formula = {line.city} = {?Word}", "Basic"),
            Band(Child(), "Details", "SectionSuppress", "{line.city} = {?Word}")
        })
        {
            // Two subreports beside each other share their lines, so count the words of each record.
            string[] printed = Text(await Print(child, place, own: Own)).Split(' '), wanted = expected.Split(' ');
            int beta = Array.IndexOf(printed, "Beta");
            Assert.Equal(wanted.TakeWhile(w => w != "Beta").Order(), printed.Take(beta).Order());
            Assert.Equal(wanted.SkipWhile(w => w != "Beta").Order(), printed.Skip(beta).Order());
        }
    }

    [Fact]
    public async Task ANewPageReadsTheParameterOfItsOwnReport()
    {
        var child = Band(Child(), "Details", "NewPageAfter", "{line.city} = {?Word}");
        string alone = Text(await Print(child, "alone", own: Own)), linked = Text(await Print(child, "linked"));
        Assert.StartsWith("Alpha Oslo Rome | Oslo Bergen ", alone);
        Assert.EndsWith(" Beta Oslo Rome | Oslo Bergen", alone);
        Assert.StartsWith("Alpha Oslo | Rome Oslo | Bergen ", linked);
        Assert.EndsWith(" Beta Oslo Rome | Oslo Bergen", linked);
    }

    // The value of the field itself can come from a parameter: 10, 40, 5 and 200 times 1 or 15.
    [Fact]
    public async Task ARuleOnTheCurrentValueSeesTheParameterOfItsOwnReport()
    {
        var child = Place(Child(("Part", "Number", "{line.amount} * {?Limit}")), "Details", "PartField", "@Part", "Formula", 4000);
        child = Format(child, "PartField", "FontColor", "If CurrentFieldValue > 100 Then crRed Else crBlue");
        using var pdf = PdfDocument.Open((await Print(child, "linked")).Pdf);
        Assert.Equal(["200.00", "150.00", "600.00", "3,000.00"], pdf.GetPage(1).GetWords().Where(w => w.Letters[0].Color.ToRGBValues() is (1, 0, 0))
            .OrderByDescending(w => w.BoundingBox.Bottom).Select(w => w.Text));
    }

    [Theory]
    [InlineData("alone", "YRYRYRYR")]
    [InlineData("linked", "YRYRYRYR")]
    public async Task ASectionColorReadsACounterOfTheReadPass(string place, string expected)
    {
        var child = Child(("Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n"));
        child = Band(child, "Details", "SectionBackColor", "If {@Count} Mod 2 = 0 Then crRed Else crYellow");
        Assert.Equal(expected, Fills(await Print(child, place, own: Own)));
        Assert.Equal(expected, Fills(await Print(Place(child, "Details", "CountField", "@Count", "Formula", 6000), place, own: Own)));
    }

    // The counter counts the selected lines: one or two of Oslo, then one of Rome.
    [Fact]
    public async Task ASectionColorCountsTheLinesOfItsOwnRecord()
    {
        var child = Select(Child(("Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n")), "{line.city} = {?Word}");
        child = Band(child, "Details", "SectionBackColor", "If {@Count} Mod 2 = 0 Then crRed Else crYellow");
        var print = await Print(child, "linked");
        Assert.Equal("Alpha Oslo Oslo Beta Rome", Text(print));
        Assert.Equal("YRY", Fills(print));
    }

    // One value of this option holds for the whole print.
    [Fact]
    public async Task AnOptionThatDiffersBetweenOpeningsGivesAWarning()
    {
        var child = Band(Child(), "Details", "KeepSectionTogether", "{?Limit} = 15");
        Assert.Empty((await Print(child, "alone", own: Own)).Warnings);
        Assert.StartsWith("Subreport Lines: Details Keep together", Assert.Single((await Print(child, "linked")).Warnings));
        var counted = Band(Child(("Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n")), "Details", "KeepSectionTogether", "{@Count} = 2");
        Assert.StartsWith("Subreport Lines: Details Keep together", Assert.Single((await Print(counted, "alone", own: Own)).Warnings));
    }

    // {?Limit} is 15 for the second record only. The print must stop there, and say in which subreport and formula.
    public static TheoryData<string, string> Divisions => new()
    {
        { "selection", "Record selection on row 1" },
        { "selection by a formula", "Record selection on row 1" },
        { "group selection", "Group selection on row 1" },
        { "group", "@Part on row 1" },
        { "total", "@Total" },
        { "formula", "@Part" },
        { "read formula", "@Read" },
        { "print formula", "@Print" },
        { "section suppress", "Details Section suppress on row 1 ({line.amount} / ({?Limit} - 15) < -99)" },
        { "section color", "Details Section background color on row 1 (If {line.amount} / ({?Limit} - 15) < -99 Then crRed Else crYellow)" },
        { "color", "City Font color on row 1 (If {line.amount} / ({?Limit} - 15) < -99 Then crRed Else crBlue)" },
        { "suppress", "City Suppress on row 1 ({line.amount} / ({?Limit} - 15) < -99)" }
    };

    [Theory]
    [MemberData(nameof(Divisions))]
    public async Task ADivisionByZeroNamesTheSubreportAndTheFormula(string kind, string formula)
    {
        const string part = "{line.amount} / ({?Limit} - 15)";
        var doc = Child(("Part", "Number", kind == "group" ? "{line.amount} / 3" : part), ("Total", "Number", "Sum({@Part})"),
            ("Read", "Number", "WhileReadingRecords; " + (kind == "read formula" ? part : "1")), ("Print", "Number", "WhilePrintingRecords; NumberVar n; n := n + " + part + "; n"));
        doc = kind switch
        {
            "selection" => Select(doc, part + " > -99"),
            "selection by a formula" => Select(doc, "{@Part} > -99"),
            "group selection" => Select(Groups(doc, "line.city"), "Sum({line.amount}, {line.city}) / ({?Limit} - 15) > -99", "Group selection"),
            "group" => Change(Groups(doc, "@Part"), "Part", part),
            "total" => Place(doc, "Report footer", "Shown", "@Total", "Formula", 4000),
            "formula" => Place(doc, "Details", "Shown", "@Part", "Formula", 4000),
            "read formula" => Place(doc, "Details", "Shown", "@Read", "Formula", 4000),
            "print formula" => Place(doc, "Details", "Shown", "@Print", "Formula", 4000),
            "section suppress" => Band(doc, "Details", "SectionSuppress", part + " < -99"),
            "section color" => Band(doc, "Details", "SectionBackColor", "If " + part + " < -99 Then crRed Else crYellow"),
            "color" => Format(doc, "City", "FontColor", "If " + part + " < -99 Then crRed Else crBlue"),
            _ => Format(doc, "City", "Suppress", part + " < -99")
        };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(doc, "linked"));
        Assert.Equal($"Subreport Lines: {formula}: Division by zero.", error.Message);
        // With the main report's 1 as its own value, nothing divides by zero.
        await Print(doc, "alone", own: new { Word = "Rome", Limit = 1 });
    }

    private static ReportDocument Change(ReportDocument doc, string name, string text)
    {
        var script = doc.Layout.Scripts.Single(s => s.Kind == "Formula field" && s.Name == name);
        return Open(doc.SetScript(new("", name, "Crystal", "Number", text) { Kind = script.Kind, Ordinal = script.Ordinal }));
    }

    // Crystal formats a band when it prints it, and it compares the link of a record before the rest of the selection.
    [Fact]
    public async Task ADivisionThatNothingNeedsStopsNoPrint()
    {
        const string color = "If {line.amount} / ({?Limit} - 15) < -1 Then crRed Else crYellow";
        var hidden = Band(Band(Child(), "Details", "SectionSuppress", "{?Limit} = 15"), "Details", "SectionBackColor", color);
        var print = await Print(hidden, "linked");
        Assert.Equal("Alpha Oslo Rome Oslo Bergen Beta", Text(print));
        // 10 / -14 and 5 / -14 are above -1.
        Assert.Equal("YRYR", Fills(print));
        var linked = Select(Child(), "{line.city} = {?Word} And {line.amount} / ({?Limit} - 15) < 0");
        Assert.Equal("Alpha Oslo Beta", Text(await Print(linked, "linked", [("Oslo", 10), ("Bergen", 5)])));
        var guarded = Band(Child(), "Details", "SectionSuppress", "If {?Limit} = 15 Then False Else {line.amount} / ({?Limit} - 15) < -1");
        Assert.Equal("Alpha Oslo Oslo Beta Oslo Rome Oslo Bergen", Text(await Print(guarded, "linked")));
    }

    // An answer that the subreport takes over from the main report is a value.
    [Theory]
    [InlineData("If HasValue({?Word}) Then {line.city} = {?Word} Else True", "Alpha Oslo Oslo Beta Oslo Oslo")]
    [InlineData("Not HasValue({?Word}) Or {line.city} = {?Word}", "Alpha Oslo Oslo Beta Oslo Oslo")]
    public async Task HasValueSeesTheAnswerOfTheMainReport(string selection, string expected)
    {
        var child = Select(Child(), selection);
        Assert.Equal(expected, Text(await Print(child, "alone")));
        Assert.Equal("Alpha Oslo Oslo Beta Rome", Text(await Print(child, "linked")));
        // A list is no value for a parameter that takes one.
        Assert.Equal("Alpha Oslo Rome Oslo Bergen Beta Oslo Rome Oslo Bergen", Text(await Print(child, "alone", list: true)));
        var shown = Place(Child(("Has", "String", "If HasValue({?Word}) Then \"has\" & {?Word} Else \"none\"")), "Report footer", "HasField", "@Has", "Formula", 0);
        Assert.EndsWith("hasOslo", Text(await Print(shown, "alone")));
    }

    // Without an answer the parameter has no value: not today, zero or midnight.
    [Theory]
    [InlineData("Date", "2026-03-15")]
    [InlineData("DateTime", "2026-03-15T10:30:00")]
    [InlineData("Time", "10:30:00")]
    [InlineData("Currency", 12.5)]
    [InlineData("Number", 12.5)]
    [InlineData("String", "Moss")]
    [InlineData("Boolean", true)]
    public async Task HasValueOfAnOptionalParameterKnowsWhetherItHasAnAnswer(string type, object answer)
    {
        var child = Parameter(Child(), new() { Name = "Due", Type = type, Optional = true });
        child = Open(child.SetScript(new("", "Has", "Crystal", "String", "If HasValue({?Due}) Then \"yes\" Else \"no\"")));
        child = Place(child, "Details", "HasField", "@Has", "Formula", 4000);
        Assert.Equal("Alpha Oslo no Beta Oslo no", Text(await Print(child, "alone", [("Oslo", 10)], own: Own)));
        Assert.Equal("Alpha Oslo no Beta Oslo no", Text(await Print(child, "linked", [("Oslo", 10)])));
        Assert.Equal("Alpha Oslo yes Beta Oslo yes", Text(await Print(child, "alone", [("Oslo", 10)], own: new { Word = "Rome", Limit = 15, Due = answer })));
        // The selection of a counter reads it too.
        var counted = Open(child.SetScript(new("", "Count", "Crystal", "String", "WhileReadingRecords; NumberVar n; n := n + 1; If HasValue({?Due}) Then \"y\" & ToText(n, 0) Else \"n\" & ToText(n, 0)")));
        counted = Place(counted, "Details", "CountField", "@Count", "Formula", 6000);
        Assert.Equal("Alpha Oslo no n1 Beta Oslo no n1", Text(await Print(counted, "alone", [("Oslo", 10)], own: Own)));
    }

    // The main report's parameter takes a list, and the subreport's one value. Nothing in the subreport may read that list.
    [Theory]
    [InlineData("alone")]
    [InlineData("linked")]
    public async Task AListInTheMainReportStopsNoFormulaOfTheSubreport(string place)
    {
        var child = Child(("Same", "Number", "If {line.city} = {?Word} Then 1 Else 2"), ("Total", "Number", "Sum({line.amount})"), ("Town", "String", "UpperCase({line.city})"));
        child = Place(Place(child, "Details", "SameField", "@Same", "Formula", 4000), "Report footer", "TotalField", "@Total", "Formula", 4000);
        child = Open(Groups(child, "line.city").InsertRunningTotal(new("", "Run", "line.amount", "Sum")));
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Field", "RunField", new(6000, 0, 1500, 240)) { Binding = "#Run", BindingKind = "Running total" }));
        child = Select(Select(child, "Sum({line.amount}, {line.city}) > 20", "Group selection"), "{@Town} <> \"PARIS\"");
        var print = await Print(child, place, [.. Lines, ("Paris", 90)], list: true, own: Own);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        // The groups Bergen 200 and Rome 40 stay. The first record of the main report links Oslo, the second one Rome.
        string[] numbers = [.. pdf.GetPages().SelectMany(p => p.GetWords().OrderByDescending(w => Math.Round(w.Letters[0].StartBaseLine.Y)).ThenBy(w => w.BoundingBox.Left)).Where(w => w.Text is "1.00" or "2.00").Select(w => w.Text)];
        Assert.Equal(place == "linked" ? ["2.00", "2.00", "2.00", "1.00"] : ["2.00", "1.00", "2.00", "1.00"], numbers);
    }

    // The band of a record that is not there has no Boolean. The report engine stopped the whole print for it.
    [Theory]
    [InlineData("{?Limit} = 15 And {@Large}")]
    [InlineData("{@Large} Or {?Limit} = 99")]
    [InlineData("Not (Not {@Large})")]
    public async Task AColorThatNeedsABooleanPrintsWithoutRecords(string rule)
    {
        var child = Band(Child(("Large", "Boolean", "{line.amount} > 20")), "Details", "SectionBackColor", "If " + rule + " Then crRed Else crYellow");
        foreach (string place in new[] { "alone", "linked" }) Assert.Equal("Alpha Beta", Text(await Print(child, place, [], own: Own)));
        // Oslo 10, Rome 40, Oslo 5 and Bergen 200, with the limit 15.
        Assert.Equal("YRYRYRYR", Fills(await Print(child, "alone", own: Own)));
    }

    // Sums: Bergen 200, Oslo 15, Rome 40 and 255 in all. The limit is 3 times 1 or 15.
    [Theory]
    [InlineData("alone", "200 255 200 255", "200 255 200 255")]
    [InlineData("linked", "200 15 40 255 200 15 40 255", "200 255 200 255")]
    [InlineData("twice", "200 255 200 255 200 255 200 255", "200 255 200 255 200 255 200 255")]
    public async Task ACrossTabCellReadsTheParameterOfItsOwnReport(string place, string first, string second)
    {
        var grid = Grid("If CurrentFieldValue > {?Limit} * 3 Then crRed Else crBlue");
        foreach (bool list in new[] { false, true })
        {
            var print = await Print(grid, place, list: list, own: Own);
            using var pdf = PdfDocument.Open(print.Pdf);
            var words = pdf.GetPages().SelectMany(p => p.GetWords().OrderByDescending(w => Math.Round(w.BoundingBox.Bottom)).ThenBy(w => w.BoundingBox.Left)).ToArray();
            int beta = Array.FindIndex(words, w => w.Text == "Beta");
            Assert.Equal(Order(first), Red(words[..beta]));
            Assert.Equal(Order(second), Red(words[beta..]));
        }

        static string Order(string values) => string.Join(" ", values.Split(' ').Order(StringComparer.Ordinal));
        static string Red(Word[] words) => Order(string.Join(" ", words.Where(w => w.Letters[0].Color.ToRGBValues() is (1, 0, 0)).Select(w => w.Text.Split('.')[0])));
    }

    [Fact]
    public async Task ACrossTabFormatThatFailsGivesAWarning()
    {
        var print = await Print(Grid("If CurrentFieldValue / ({?Limit} - 15) > 1 Then crRed Else crBlue"), "linked");
        Assert.Equal("Subreport Lines: a cross-tab cell keeps its stored FontColor, because the formula \"If CurrentFieldValue / ({?Limit} - 15) > 1 Then crRed Else crBlue\" fails: Division by zero.",
            Assert.Single(print.Warnings));
    }

    private static ReportDocument Grid(string color)
    {
        var doc = Child();
        doc = Open(doc.InsertCrossTab(new("", Section(doc, "Report header"), "Grid", 0, 0, ["line.city"], ["line.word"], "line.amount")));
        foreach (int index in doc.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.GridId != null && o.Kind == "Field" && o.FormatIndex != null &&
            o.Binding is not ("line.city" or "line.word")).Select(o => o.FormatIndex!.Value).ToArray())
            doc = Open(doc.SetObjectFormat(new(new("", index), [new("FontColor", Formula: color)])));
        return Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", "true")])));
    }
}
