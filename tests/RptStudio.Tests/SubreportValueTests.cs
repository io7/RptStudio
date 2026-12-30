using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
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

    // The two records of the main report with the test's own rows, values and links. Cut is a parameter of the subreport only.
    private static async Task<PrintedReport> PrintRows(ReportDocument child, object[] rows, object? own = null, bool linked = false, ReportDocument? main = null, object? answers = null, bool onDemand = false)
    {
        var (file, data) = Stored(child, rows, own, linked, main, answers, onDemand);
        return await PrintedReport.RenderAsync(file, data);
    }

    // The on-demand subreport of the first record, as the editor opens it from the print.
    private static async Task<PrintedReport> Opened(ReportDocument child, object[] rows, ReportDocument main, object answers)
    {
        var (file, data) = Stored(child, rows, null, false, main, answers, true);
        return await SubreportPreview.RenderAsync(file, data, [(await PrintedReport.RenderAsync(file, data)).Links[0].Target]);
    }

    private static (byte[] File, JsonElement Data) Stored(ReportDocument child, object[] rows, object? own, bool linked, ReportDocument? main, object? answers, bool onDemand)
    {
        main = Place(main ?? Table("main"), "Details", "Name", "main.city", null, 0);
        int details = Section(main, "Details");
        main = Open(main.InsertControl(new("", details, "Subreport", "First", new(0, 300, 11000, 600)) { ReportName = "Lines", Report = child.SaveDesign(new()) }));
        var place = main.Layout.Sections[details].Objects.Single(o => o.Name == "First");
        foreach (var (parameter, field) in linked ? new[] { ("Word", "main.word"), ("Cut", "main.amount") } : [])
            if (child.Layout.Parameters.Any(p => p.Name == parameter)) main = Open(main.SetSubreportLink(new(place.Id, parameter, field, "Add")));
        if (onDemand) main = Open(main.SetObjectFormat(new(new("", place.FormatIndex!.Value), [new("OnDemand", "true")])));
        var data = new Dictionary<string, object?>
        {
            ["rows"] = new[] { ("Alpha", 1, "Oslo"), ("Beta", 15, "Rome") }.Select(r => new Dictionary<string, object> { ["main.city"] = r.Item1, ["main.amount"] = r.Item2, ["main.word"] = r.Item3 }),
            ["subreports"] = new Dictionary<string, object> { ["Lines"] = rows }, ["parameters"] = answers ?? Home
        };
        if (own != null) data["subreportParameters"] = new Dictionary<string, object> { ["Lines"] = own };
        return (main.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
    }

    private static Dictionary<string, object?> Row(string? city, object? amount, string? word = null)
    {
        var row = new Dictionary<string, object?> { ["line.amount"] = amount };
        if (city != null) row["line.city"] = city;
        if (word != null) row["line.word"] = word;
        return row;
    }

    [Theory]
    [InlineData("Report header", "Next")]
    [InlineData("Report footer", "Previous")]
    public async Task AStaticChildHeadingCanUseANeighborColor(string section, string direction)
    {
        var child = Child();
        child = Open(child.InsertControl(new("", Section(child, section), "Text", "Tag", new(0, 0, 1500, 220), "Marker")));
        child = Format(child, "Tag", "BackColor", $"If {direction}IsNull({{line.amount}}) Or {direction}({{line.amount}}) = 0 Then crYellow Else crWhite");
        child = Open(GroupOrderPrintTests.ConvertNulls(child.SaveDesign(new())));
        foreach (int value in new[] { 0, 3 })
        {
            var print = await Print(child, "alone", [("Rome", 5), ("Oslo", value), ("Bergen", 5)], own: Own);
            Assert.Empty(print.Warnings);
            Assert.Equal(value == 0 ? "YY" : "", Fills(print));
        }
    }

    [Fact]
    public async Task EmptyDetailsKeepTheNeighborColorOfEachLinkedChild()
    {
        var child = Select(Child(), "{line.city} = {?Word}");
        child = Open(child.InsertControl(new("", Section(child, "Details"), "Text", "Tag", new(4400, 0, 1500, 220), "Marker")));
        child = Format(child, "Tag", "BackColor", "If NextIsNull({line.amount}) Then crYellow Else crWhite");
        child = Open(GroupOrderPrintTests.ConvertNulls(child.SaveDesign(new())));
        var print = await Print(child, "linked", [("Oslo", 10), ("Oslo", null)]);
        Assert.Empty(print.Warnings);
        Assert.Equal("Alpha Oslo Marker Oslo Marker Beta Marker", Text(print));
        // The null on Alpha's second record converts to zero. Its last record and Beta's empty copy have no neighbor.
        Assert.Equal("YY", Fills(print));
    }

    [Theory]
    [InlineData(null, "Crystal")]
    [InlineData("True", "Crystal")]
    [InlineData("(true); // always hidden", "Crystal")]
    [InlineData("Formula = True", "Basic")]
    [InlineData("False", "Crystal")]
    public async Task LinkedDetailsRespectConstantTextSuppressionAfterSelection(string? condition, string syntax)
    {
        var child = Select(Child(), "{line.city} = {?Word}");
        int detail = Section(child, "Details");
        child = Open(child.InsertControl(new("", detail, "Text", "Tag", new(4400, 0, 1500, 220), "Marker")));
        child = Format(child, "Tag", "BackColor", "crRed");
        int index = child.Layout.Sections[detail].Objects.Single(o => o.Name == "Tag").FormatIndex!.Value;
        child = condition == null
            ? Open(child.SetObjectFormat(new(new("", index), [new("Suppress", "true")])))
            : Open(child.SetObjectFormat(new(new("", index), [new("Suppress", Formula: condition, Syntax: syntax)])));
        string marker = condition == "False" ? " Marker" : "";
        await Check([], $"Alpha{marker}{marker} Beta{marker}{marker}");
        await Check([("Bergen", 10)], $"Alpha{marker}{marker} Beta{marker}{marker}");
        await Check([("Oslo", 10)], $"Alpha Oslo{marker} Oslo{marker} Beta{marker}{marker}");
        await Check([("Rome", 10)], $"Alpha{marker}{marker} Beta Rome{marker} Rome{marker}");

        async Task Check((string City, object? Amount)[] rows, string expected)
        {
            var print = await Print(child, "twice linked", rows);
            Assert.Empty(print.Warnings);
            Assert.Empty(print.Links);
            Assert.Equal(expected, Text(print));
            if (marker == "") Assert.Empty(Fills(print));
        }
    }

    [Theory]
    [InlineData("Report header")]
    [InlineData("Report footer")]
    [InlineData("Group header 0")]
    [InlineData("Group footer 0")]
    [InlineData("Details")]
    public async Task AFilteredChildKeepsConstantTextFormatting(string band)
    {
        var child = Select(Groups(Child(), "line.city"), "{line.city} = {?Word}");
        int index = Section(child, band);
        child = Open(child.InsertControl(new("", index, "Text", "Tag", new(6200, 50, 1500, 240), "Marker")));
        child = Format(Format(child, "Tag", "BackColor", "crYellow"), "Tag", "FontColor", "crRed");
        var empty = await Print(child, "linked", []);
        var filtered = await Print(child, "linked", [("Bergen", 10)]);
        // A text object retains its run font even with a stored object font formula.
        foreach (var print in new[] { empty, filtered })
        {
            Assert.Empty(print.Warnings);
            Assert.Equal("Alpha Marker Beta Marker", Text(print));
            Assert.Equal("YY", Fills(print));
        }
        var mixed = await Print(child, "linked", [("Rome", 10)]);
        Assert.Empty(mixed.Warnings);
        Assert.Equal("YY", Fills(mixed));
    }

    [Theory]
    [InlineData("Report header")]
    [InlineData("Report footer")]
    [InlineData("Group header 0")]
    [InlineData("Group footer 0")]
    public async Task AFilteredChildKeepsUnconditionallyHiddenTextHidden(string band)
    {
        var child = Select(Groups(Child(), "line.city"), "{line.city} = {?Word}");
        int index = Section(child, band);
        child = Open(child.InsertControl(new("", index, "Text", "Tag", new(6200, 50, 1500, 240), "Marker")));
        child = Format(Format(child, "Tag", "BackColor", "crRed"), "Tag", "Suppress", "True");
        foreach (var rows in new (string, object?)[][] { [], [("Bergen", 10)], [("Rome", 10)] })
        {
            var print = await Print(child, "twice linked", rows);
            Assert.Empty(print.Warnings);
            Assert.DoesNotContain("Marker", Text(print));
            Assert.Empty(Fills(print));
        }
    }

    // The words of the print in reading order, with a mark for each red one.
    private static string Text(PrintedReport print)
    {
        using var pdf = PdfDocument.Open(print.Pdf);
        return string.Join(" | ", pdf.GetPages().Select(page => string.Join(" ", page.GetWords().Where(w => !decimal.TryParse(Number(w.Text), System.Globalization.CultureInfo.InvariantCulture, out _))
            .OrderByDescending(w => Math.Round(w.Letters[0].StartBaseLine.Y)).ThenBy(w => w.BoundingBox.Left)
            .Select(w => w.Text + (w.Letters[0].Color.ToRGBValues() is (1, 0, 0) ? "*" : "")))));
    }

    // A print has the numbers of its locale, such as a comma and another minus sign in Norwegian.
    private static string Number(string text) => text.Replace(',', '.').Replace('\u2212', '-');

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
    // The clock is the same for the whole print, and the counter is known when the subreport opens. The second of four lines goes.
    [Theory]
    [InlineData("alone")]
    [InlineData("linked")]
    public async Task ASuppressionComparesACounterOfTheReadPassWithTheClock(string place)
    {
        var child = Child(("Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n"));
        child = Band(child, "Details", "SectionSuppress", "{@Count} = 2 And {?Limit} > 0 And PrintDate > Date(2000, 1, 1)");
        Assert.Equal("Alpha Oslo Oslo Bergen Beta Oslo Oslo Bergen", Text(await Print(child, place, own: Own)));
        child = Band(child, "Details", "SectionSuppress", "{@Count} * 0 + 1 > Hour(PrintTime) * 0 And {@Count} = 2");
        Assert.Equal("Alpha Oslo Oslo Bergen Beta Oslo Oslo Bergen", Text(await Print(child, place, own: Own)));
    }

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
        { "total in a text", "@Part on row 1" },
        { "formula", "@Part" },
        { "read formula", "@Read" },
        { "print formula", "@Print" },
        { "print formula with its own color rule", "@Print" },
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
            "total in a text" => Open(doc.InsertControl(new("", Section(doc, "Report footer"), "Text", "Caption", new(0, 0, 4000, 300), "Total {Sum of @Part}"))),
            "total" => Place(doc, "Report footer", "Shown", "@Total", "Formula", 4000),
            "formula" => Place(doc, "Details", "Shown", "@Part", "Formula", 4000),
            "read formula" => Place(doc, "Details", "Shown", "@Read", "Formula", 4000),
            "print formula" => Place(doc, "Details", "Shown", "@Print", "Formula", 4000),
            "print formula with its own color rule" => Format(Place(doc, "Details", "Shown", "@Print", "Formula", 4000),
                "Shown", "FontColor", "If {@Print} > 0 Then crRed Else crBlue"),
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

    [Theory]
    [InlineData(true, "YR")]
    [InlineData(false, "Y")]
    public async Task AColorReadingItsOwnPrintedFormulaRespectsNulls(bool defaults, string fills)
    {
        var doc = Place(Child(("Part", "Number", "WhilePrintingRecords; {line.amount}")), "Details", "Shown", "@Part", "Formula", 4000);
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Shown").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", at), [new("BackColor", Formula: "If {@Part} = 0 Then crRed Else crYellow",
            Syntax: "Crystal") { DefaultValuesForNulls = defaults }])));
        var data = JsonSerializer.SerializeToElement(new { rows = new[] { Row("Oslo", 5), Row("Rome", null) }, parameters = Home });
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), data);
        Assert.Equal(fills, Fills(print));
    }

    [Theory]
    [InlineData("WhilePrintingRecords; NumberVar", "Alpha Oslo Visit1 Rome Visit2* Beta Oslo Visit1 Rome Visit2*")]
    [InlineData("Shared NumberVar", "Alpha Oslo Visit1 Rome Visit2* Beta Oslo Visit3* Rome Visit4")]
    public async Task TheColorOfAPrintedFormulaUsesItsValueOnce(string declaration, string expected)
    {
        var child = Place(Child(("Count", "String", declaration + " n; n := n + 1; \"Visit\" & ToText(n, 0)")),
            "Details", "Counter", "@Count", "Formula", 4000);
        child = Format(child, "Counter", "FontColor", "If {@Count} = \"Visit2\" Or {@Count} = \"Visit3\" Then crRed Else crBlue");
        var print = await Print(child, "linked", [("Oslo", 10), ("Rome", 20)]);
        Assert.Equal(expected, Text(print));
        Assert.Empty(print.Warnings);
    }

    private static ReportDocument Change(ReportDocument doc, string name, string text, string type = "Number")
    {
        var script = doc.Layout.Scripts.Single(s => s.Kind == "Formula field" && s.Name == name);
        return Open(doc.SetScript(new("", name, "Crystal", type, text) { Kind = script.Kind, Ordinal = script.Ordinal }));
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

    // The second row divides by zero, and another part of the selection leaves it out. A link that is a formula, a row without the column of
    // the link, and a link behind HasValue have the same answer.
    [Theory]
    [InlineData("{@Key} = {?Word} And 100 / ({line.amount} - 20) < 0", "Bergen")]
    [InlineData("{line.city} = {?Word} And 100 / ({line.amount} - 20) < 0", null)]
    [InlineData("100 / ({line.amount} - 20) < 0 And (Not HasValue({?Cut}) Or {line.amount} = {?Cut})", "Oslo")]
    public async Task ARecordThatIsNotInTheSubreportStopsNoPrint(string selection, string? city)
    {
        var child = Parameter(Child(("Key", "String", "{line.city}")), new() { Name = "Cut", Type = "Number" });
        var print = await PrintRows(Select(child, selection), [Row("Oslo", 1), Row(city, 20)], linked: true);
        Assert.Equal("Alpha Oslo Beta", Text(print));
    }

    // The comparison with the parameter is no link here, so the record is in the subreport.
    [Theory]
    [InlineData("{line.city} = {?Word} And 100 / ({line.amount} - 20) < 0")]
    [InlineData("{line.city} = {?Word} And {line.amount} > 100 / ({line.amount} - 20)")]
    [InlineData("({line.amount} + 0) / ({line.amount} - 20) < 0 And {line.city} = {?Word}")]
    [InlineData("Not ({line.city} = \"Paris\") And {line.city} = {?Word} And 100 / ({line.amount} - 20) < 0")]
    [InlineData("100 / ({line.amount} - 20) < 0 And {line.city} = {?Word} And IsNull({line.word})")]
    public async Task ASelectionThatFailsBesideAParameterStopsThePrint(string selection)
    {
        var child = Select(Child(), selection);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(child, [Row("Oslo", 1), Row("Rome", 20), Row("Bergen", 2, "w")], own: Own));
        Assert.Equal("Subreport Lines: Record selection on row 2: Division by zero.", error.Message);
        Assert.Equal("Alpha Oslo Beta Oslo", Text(await PrintRows(child, [Row("Oslo", 1), Row("Rome", 20), Row("Bergen", 2, "w")], own: new { Word = "Oslo", Limit = 1 })));
        // No record has the column of the word.
        error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(child, [Row("Oslo", 1), Row("Rome", 20)], own: Own));
        Assert.Equal("Subreport Lines: Record selection on row 2: Division by zero.", error.Message);
    }

    // The third record divides by zero in the total, and the selection leaves it out. The others take more than one request.
    [Fact]
    public async Task AnExcludedRecordStopsNoTotalOfManyRecords()
    {
        var child = Child(("Part", "Number", "{?Limit} / {line.amount}"));
        child = Open(child.InsertControl(new("", Section(child, "Report footer"), "Text", "Caption", new(0, 0, 4000, 300), "Total {Sum of @Part}")));
        child = Band(child, "Details", "SectionSuppress", "true");
        object[] rows = [.. Enumerable.Range(1, 150).Select(i => Row("Oslo", i == 3 ? 0 : 2))];
        var print = await PrintRows(Select(child, "{line.city} = {?Word} And {line.amount} <> 0"), rows, own: new { Word = "Oslo", Limit = 1 });
        using var pdf = PdfDocument.Open(print.Pdf);
        // 149 halves.
        Assert.Equal(2, pdf.GetPages().SelectMany(p => p.GetWords()).Count(w => Number(w.Text).StartsWith("74.5", StringComparison.Ordinal)));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(Select(child, "{line.city} = {?Word}"), rows, own: new { Word = "Oslo", Limit = 1 }));
        Assert.Equal("Subreport Lines: @Part on row 3: Division by zero.", error.Message);
    }

    // The formula of the group reads the parameter through a formula of the read pass.
    [Fact]
    public async Task AGroupThatFailsThroughTheReadPassStopsThePrint()
    {
        var child = Child(("Rate", "Number", "WhileReadingRecords; {?Limit} - 15"), ("Part", "Number", "{line.amount} / 3"));
        child = Change(Groups(child, "@Part"), "Part", "{line.amount} / {@Rate}");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(child, "linked"));
        Assert.Equal("Subreport Lines: @Part on row 1: Division by zero.", error.Message);
        // With a limit of 1 the rate is negative, so the largest amount is first.
        Assert.Equal("Alpha Bergen Rome Oslo Oslo | Beta Bergen Rome Oslo Oslo", Text(await Print(child, "alone", own: new { Word = "Rome", Limit = 1 })));
    }

    // A formula in a band can read the parameter through a formula of the read pass too.
    [Fact]
    public async Task AFormulaThatFailsThroughTheReadPassStopsThePrint()
    {
        var child = Child(("Rate", "Number", "WhileReadingRecords; {?Limit} - 15"), ("Part", "Number", "{line.amount} / {@Rate}"));
        child = Place(child, "Details", "PartField", "@Part", "Formula", 4000);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(child, "linked"));
        Assert.Equal("Subreport Lines: @Part: Division by zero.", error.Message);
        Assert.Contains("Oslo", Text(await Print(child, "alone", own: new { Word = "Rome", Limit = 1 })));
    }

    // The data can have an answer or the value of a formula for one record, and the print takes those.
    [Fact]
    public async Task ARecordWithValuesOfItsOwnStopsNoPrint()
    {
        var first = Row("Oslo", 10);
        first["?Limit"] = 15;
        var child = Select(Child(), "If HasValue({?Limit}) Then True Else 100 / {line.amount} > 0");
        Assert.Equal("Alpha Oslo Rome Beta Oslo Rome", Text(await PrintRows(child, [first, Row("Rome", 0)], own: new { Word = "Oslo", Limit = 15 })));
        var rated = Row("Oslo", 0);
        rated["@Rate"] = 2;
        child = Groups(Child(("Rate", "Number", "{line.amount} + 0"), ("Part", "Number", "{?Limit} / {@Rate}")), "@Rate");
        child = Open(child.InsertControl(new("", Section(child, "Report footer"), "Text", "Caption", new(0, 0, 4000, 300), "Total {Sum of @Part}")));
        Assert.Contains("Total", Text(await PrintRows(child, [rated], own: new { Word = "Oslo", Limit = 10 })));
        // The next record has no value of its own.
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(child, [rated, Row("Rome", 0)], own: new { Word = "Oslo", Limit = 10 }));
        Assert.Equal("Subreport Lines: @Part on row 2: Division by zero.", error.Message);
        // Without the group nothing else calculates a formula for each record.
        var footer = Child(("Rate", "Number", "{line.amount} + 0"), ("Part", "Number", "{?Limit} / {@Rate}"));
        footer = Open(footer.InsertControl(new("", Section(footer, "Report footer"), "Text", "Caption", new(0, 0, 4000, 300), "Total {Sum of @Part}")));
        error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(footer, [rated, Row("Rome", 0)], own: new { Word = "Oslo", Limit = 10 }));
        Assert.Equal("Subreport Lines: @Part on row 2: Division by zero.", error.Message);
        var none = Row("Oslo", 5);
        none["@Rate"] = null;
        footer = Change(footer, "Part", "If {@Rate} = 5 Then {?Limit} / ({line.amount} - 5) Else 0");
        Assert.Contains("Total", Text(await PrintRows(footer, [none], own: new { Word = "Oslo", Limit = 10 })));
        // The value of the record is for that formula only, and it can be no value.
        var selected = Select(child, "{?Limit} / {line.amount} > 0");
        error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(selected, [rated], own: new { Word = "Oslo", Limit = 10 }));
        Assert.Equal("Subreport Lines: Record selection on row 1: Division by zero.", error.Message);
        rated["line.amount"] = 5;
        rated["@Rate"] = null;
        child = Change(child, "Part", "If {@Rate} = 5 Then {?Limit} / ({line.amount} - 5) Else 0");
        Assert.Contains("Total", Text(await PrintRows(child, [rated], own: new { Word = "Oslo", Limit = 10 })));
    }

    // A number joined to text uses two places, also in the key of a link.
    [Fact, Culture("en-US")]
    public async Task ALinkOnATextOfANumberHasTheRightRecords()
    {
        var child = Parameter(Child(("Key", "String", "If ({line.amount} & \"\") = \"5.00\" Then {line.city} Else \"none\"")), new() { Name = "Cut", Type = "Number" });
        child = Format(Select(child, "{@Key} = {?Word}"), "City", "FontColor", "If {line.amount} > {?Cut} Then crRed Else crBlue");
        Assert.Equal("Alpha Oslo* Beta Rome", Text(await PrintRows(child, [Row("Oslo", 5), Row("Oslo", 6), Row("Rome", 5)], linked: true)));
        // A number can come through a formula too.
        child = Open(child.SetScript(new("", "Five", "Crystal", "Number", "5")));
        child = Change(child, "Key", "If ({@Five} & \"\") = \"5.00\" Then {line.city} Else \"none\"", "String");
        Assert.Equal("Alpha Oslo* Beta Rome", Text(await PrintRows(child, [Row("Oslo", 5), Row("Rome", 5)], linked: true)));
    }

    // Only a record selected by the link can stop the print.
    [Fact, Culture("en-US")]
    public async Task ASelectionBesideALinkOnATextOfANumberStopsForItsOwnRecordsOnly()
    {
        var child = Parameter(Child(("Key", "String", "If ({line.amount} & \"\") = \"5.00\" Then {line.city} Else \"Rome\"")), new() { Name = "Cut", Type = "Number" });
        child = Select(child, "{@Key} = {?Word} And (100 / ({?Cut} - 15) > 0 Or {?Cut} = 1)");
        Assert.Equal("Alpha Oslo Beta", Text(await PrintRows(child, [Row("Oslo", 5)], linked: true)));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(child, [Row("Oslo", 5), Row("Rome", 5)], linked: true));
        Assert.Equal("Subreport Lines: Record selection on row 2: Division by zero.", error.Message);
        // A division in the link that does not fail changes nothing.
        var divided = Change(child, "Key", "If ({line.amount} & \"\") = \"5.00\" And 10 / {line.amount} > 0 Then {line.city} Else \"Rome\"", "String");
        Assert.Equal("Alpha Oslo Beta", Text(await PrintRows(divided, [Row("Oslo", 5)], linked: true)));
        // The report engine takes infinity, and leaves out the record of Rome with it.
        var plain = Select(Change(child, "Key", "{line.city}", "String"), "{@Key} = {?Word} And 100 / ({line.amount} - 20) < 0");
        var print = await PrintRows(plain, [Row("Oslo", 1), Row("Rome", 20), Row("Rome", 2)], linked: true);
        Assert.Equal("Alpha Oslo Beta Rome", Text(print));
        Assert.Equal("Subreport Lines: Record selection on row 2: Division by zero. The print leaves this record out.", Assert.Single(print.Warnings));
        // A total that fails for the same record hides nothing.
        var total = Open(plain.SetScript(new("", "Part", "Crystal", "Number", "10 / ({line.amount} - 20)")));
        total = Open(total.InsertControl(new("", Section(total, "Report footer"), "Text", "Caption", new(0, 0, 4000, 300), "Total {Sum of @Part}")));
        print = await PrintRows(total, [Row("Oslo", 1), Row("Rome", 20), Row("Rome", 2)], linked: true);
        Assert.Equal("Subreport Lines: Record selection on row 2: Division by zero. The print leaves this record out.", Assert.Single(print.Warnings));
        // Neither does a blank section.
        var (file, data) = Stored(plain, [Row("Oslo", 1), Row("Rome", 20)], null, true, null, null, false);
        var main = Band(ReportDocument.Open(file), "Details", "SuppressBlankSection", "True");
        print = await PrintedReport.RenderAsync(main.SetObjectFormat(new(new("", main.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "First").FormatIndex!.Value), [new("SuppressBlankSubreport", "true")])), data);
        Assert.Equal("Subreport Lines: Record selection on row 2: Division by zero. The print leaves this record out.", Assert.Single(print.Warnings));
        // The formula engine takes 4 MiB. It needs the link only for a record that fails.
        var texts = Select(Open(Child(("Key", "String", "{line.word}")).SaveDesign(new())), "{@Key} = {?Word} And {?Limit} / {line.amount} > 0");
        Assert.Equal("Alpha Rome Beta", Text(await PrintRows(texts, [Row("Rome", 5, "Oslo"), Row("Oslo", 5, new string('x', 4_300_000))], linked: true)));
        texts = Select(texts, "{@Key} = {?Word} And ({@Key} = \"Never\" Or 100 / {line.amount} > 0)");
        Assert.Equal("Alpha Rome Beta", Text(await PrintRows(texts, [Row("Rome", 5, "Oslo"), Row("Oslo", 5, new string('x', 4_300_000))], linked: true)));
        // A note is no text of the formula.
        var noted = Select(Open(child.SetScript(new("", "Gate", "Crystal", "Number", "// cap & floor\n{line.amount} + 1"))), "{@Gate} > 0 And {?Cut} / ({line.amount} - 5) < 0 // \"&\"");
        error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(noted, [Row("Oslo", 5)], linked: true));
        Assert.Equal("Subreport Lines: Record selection on row 1: Division by zero.", error.Message);
        // A position that a text does not have fails too.
        var letter = Select(child, "({line.word}[{line.amount}] & \"x\") = \"Ax\" And {?Cut} / {line.amount} > 0");
        print = await PrintRows(letter, [Row("Oslo", 70_000, "AB")], linked: true);
        Assert.Equal("Alpha Beta", Text(print));
        Assert.StartsWith("Subreport Lines: Record selection on row 1: ", Assert.Single(print.Warnings));
        // The link can be part of a longer condition.
        var longer = Select(child, "({@Key} = {?Word} Or {?Word} = \"All\") And (100 / ({?Cut} - 15) > 0 Or {?Cut} = 1)");
        Assert.Equal("Alpha Oslo Beta", Text(await PrintRows(longer, [Row("Oslo", 5)], linked: true)));
        longer = Select(child, "({@Key} = {?Word} And 100 / ({?Cut} - 15) > 0) Or {?Cut} = 1 And {@Key} = {?Word}");
        Assert.Equal("Alpha Oslo Beta", Text(await PrintRows(longer, [Row("Oslo", 5)], linked: true)));
        longer = Select(child, "{@Key} = {?Word} And ({@Key} = \"Never\" Or 100 / ({line.amount} - 5) > 0)");
        error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(longer, [Row("Oslo", 5)], linked: true));
        Assert.Equal("Subreport Lines: Record selection on row 1: Division by zero.", error.Message);
        // A formula can use the text for another result.
        var number = Open(child.SetScript(new("", "Num", "Crystal", "Number", "If ({line.amount} & \"\") = \"5.00\" Then 1 Else 15")));
        number = Select(number, "{@Num} = {?Cut} And (100 / ({?Cut} - 15) > 0 Or {?Cut} = 1)");
        Assert.Equal("Alpha Oslo Beta", Text(await PrintRows(number, [Row("Oslo", 5)], linked: true)));
    }

    // Many long texts are more than one request to the formula engine takes.
    [Fact]
    public async Task ASelectionOverLongRecordsPrints()
    {
        string word = new('n', 70_000);
        var rows = Enumerable.Range(1, 64).Select(i => Row(i == 9 ? "Oslo" : "Rome", i == 9 ? 9 : -i, word)).ToArray();
        var child = Select(Child(), "{line.amount} / {?Limit} > 0");
        Assert.Equal("Alpha Oslo Beta Oslo", Text(await PrintRows(child, rows, own: Own)));
        // One text alone is too long for a request, and no formula reads it. It can have the name of a column that one reads.
        var note = Row("Oslo", 9);
        note["notes.amount"] = new string('n', 4_300_000);
        Assert.Equal("Alpha Oslo Beta Oslo", Text(await PrintRows(child, [note], own: Own)));
        Assert.Equal("Alpha Oslo Beta Oslo", Text(await PrintRows(child, [Row("Oslo", 9, new('n', 4_300_000))], own: Own)));
    }

    // The rule has one value for the whole print also when nobody answers the parameter.
    [Fact]
    public async Task AnOptionOfAParameterWithoutAnAnswerIsSet()
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true });
        child = Open(child.InsertControl(new("", Section(child, "Report header"), "Text", "Title", new(6000, 0, 2000, 240), "Title")));
        object[] rows = [Row("Oslo", 1), Row("Rome", 2)];
        async Task<double> Under(string? rule)
        {
            var print = await PrintRows(rule == null ? child : Band(child, "Report header", "Underlay", rule), rows, own: Own);
            Assert.Empty(print.Warnings);
            using var pdf = PdfDocument.Open(print.Pdf);
            var words = pdf.GetPage(1).GetWords().ToArray();
            return Math.Round(words.First(w => w.Text == "Title").BoundingBox.Bottom - words.First(w => w.Text == "Rome").BoundingBox.Bottom, 1);
        }
        double under = await Under("true"), above = await Under(null);
        Assert.NotEqual(under, above);
        Assert.Equal(under, await Under("Not HasValue({?Cut})"));
        Assert.Equal(above, await Under("HasValue({?Cut})"));
    }

    // The data has no column for the word in any row, so the report engine keeps the rule, with the value of the parameter that it has.
    [Theory]
    [InlineData("IsNull({line.word}) And {?Cut} = 15")]
    [InlineData("{?Cut} = 15 And IsNull({line.word})")]
    public async Task ANewPageOnAColumnThatTheDataLeavesOutKeepsItsValue(string rule)
    {
        var child = Band(Parameter(Child(), new() { Name = "Cut", Type = "Number" }), "Details", "NewPageAfter", rule);
        Assert.StartsWith("Alpha Oslo Rome | Beta Oslo | Rome", Text(await PrintRows(child, [Row("Oslo", 1), Row("Rome", 2)], linked: true)));
        // Only one record has the column.
        Assert.StartsWith("Alpha Oslo Rome Bergen | Beta Oslo | Rome Bergen", Text(await PrintRows(child, [Row("Oslo", 1), Row("Rome", 2, "x"), Row("Bergen", 3)], linked: true)));
    }

    // Only the color of an empty band prints, and it keeps its place.
    [Fact]
    public async Task AnEmptyBandKeepsItsColorWhenItsRuleCanFail()
    {
        var child = Groups(Child(), "line.city");
        int footer = Section(child, "Group footer 0");
        foreach (string id in child.Layout.Sections[footer].Objects.Where(o => o.CanDelete).Select(o => o.Name).ToArray())
            child = Open(child.DeleteControl(child.Layout.Sections[footer].Objects.Single(o => o.Name == id).Id));
        // The last records of the groups are Bergen 200, Oslo 5 and Rome 40, here divided by -8.
        child = Band(child, "Group footer 0", "SectionBackColor", "If {line.amount} / ({?Limit} - 15) < -1 Then crRed Else crYellow");
        Assert.Equal("RYRRYR", Fills(await Print(child, "alone", own: new { Word = "Rome", Limit = 7 })));
        // The limit of the first record is 1, and of the second one 15. The band can take the color of a record that it does not print, so this is a warning.
        var print = await Print(child, "linked");
        Assert.Equal("RYR", Fills(print));
        Assert.Equal("Subreport Lines: Group footer 0 Section background color keeps its stored value for some records (If {line.amount} / ({?Limit} - 15) < -1 Then crRed Else crYellow): Division by zero.",
            Assert.Single(print.Warnings));
    }

    // The report engine compares with a date that has no answer, and it hides the band, as in a report on its own.
    [Fact]
    public async Task ASuppressionByADateWithoutAnAnswerStaysAsItWas()
    {
        var child = Parameter(Child(("Day", "Date", "Date(2026, 1, 1) + {line.amount}")), new() { Name = "Due", Type = "Date" });
        var late = Band(child, "Details", "SectionSuppress", "{@Day} > {?Due}");
        Assert.Equal("Alpha Beta", Text(await PrintRows(late, [Row("Oslo", 10)], linked: true)));
        Assert.Equal("Alpha Beta", Text(await PrintRows(late, [Row("Oslo", 10)], own: new { Word = "Oslo", Limit = 1 })));
        Assert.Equal("Alpha Oslo Beta Oslo", Text(await PrintRows(late, [Row("Oslo", 10), Row("Rome", 30)], own: new { Word = "Oslo", Limit = 1, Due = "2026-01-15" })));
        // A rule that asks for an answer has its value.
        var asks = Band(child, "Details", "SectionSuppress", "HasValue({?Due}) And {@Day} > {?Due}");
        Assert.Equal("Alpha Oslo Beta Oslo", Text(await PrintRows(asks, [Row("Oslo", 10)], own: new { Word = "Oslo", Limit = 1 })));
        var other = Band(child, "Details", "SectionSuppress", "// HasValue({?Due})\n{@Day} > {?Due}");
        Assert.Equal("Alpha Beta", Text(await PrintRows(other, [Row("Oslo", 10)], own: new { Word = "Oslo", Limit = 1 })));
        // The answer can be one of the record.
        var answered = Row("Oslo", 10);
        answered["?Due"] = "2026-01-15";
        Assert.Equal("Alpha Oslo Beta Oslo", Text(await PrintRows(late, [answered], own: new { Word = "Oslo", Limit = 1 })));
    }

    // The formula engine has a limit for one request. Records that reach it together are checked in smaller parts.
    [Fact]
    public async Task ManyHeavyRecordsAreStillChecked()
    {
        var child = Select(Child(("Slow", "Number", "Local NumberVar i := 0; While i < 3000 Do i := i + 1; i")), "{@Slow} > 0 And {?Limit} / ({line.amount} - 5) > 0");
        var rows = Enumerable.Range(0, 40).Select(i => Row("Oslo", i == 39 ? 5 : 6)).ToArray();
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(child, rows, own: new { Word = "Oslo", Limit = 1 }));
        Assert.Equal("Subreport Lines: Record selection on row 40: Division by zero.", error.Message);
    }

    // The group with the zero is left out after the records are read.
    [Fact]
    public async Task AnEmptyBandOfALeftOutGroupStopsNoPrint()
    {
        var child = Groups(Child(), "line.city");
        int details = Section(child, "Details");
        foreach (string id in child.Layout.Sections[details].Objects.Where(o => o.CanDelete).Select(o => o.Name).ToArray())
            child = Open(child.DeleteControl(child.Layout.Sections[details].Objects.Single(o => o.Name == id).Id));
        child = Band(Select(child, "Sum({line.amount}, {line.city}) > 0", "Group selection"), "Details", "SectionBackColor", "If {?Limit} / {line.amount} > 0.1 Then crRed Else crYellow");
        var print = await PrintRows(child, [Row("Oslo", 5), Row("Rome", 0), Row("Bergen", 200)], own: new { Word = "Oslo", Limit = 1 });
        Assert.Contains("Bergen", Text(print));
        Assert.DoesNotContain("Rome", Text(print));
        Assert.Contains("keeps its stored value for some records", Assert.Single(print.Warnings));
    }

    // A band that does not print needs no format, whatever it holds.
    [Theory]
    [InlineData("text")]
    [InlineData("box")]
    public async Task AFormatThatFailsInAHiddenBandStopsNoPrint(string content)
    {
        var child = Table("line");
        int details = Section(child, "Details");
        if (content == "text")
        {
            var font = new ReportFont("Arial", 10, false, false, false, false);
            child = Open(child.InsertControl(new("", details, "Text", "Caption", new(0, 0, 4000, 300), "Town")));
            child = Open(TextContentTests.Set(child, "Caption", new TextContentParagraph([new("at ", font) { Color = "#000000" }, new("", font) { FieldKind = "Database", Field = "line.city", Color = "#000000" }])));
            var part = new FormatTarget("", TextContentTests.Named(child, "Caption").FormatIndex!.Value) { TextElement = 1 };
            child = Open(child.SetObjectFormat(new(part, [new("FontColor", Formula: "If {line.city} = {?Word} Then crRed Else crBlue", Syntax: "Crystal"), new("FontSize", Formula: "100 / {line.amount}", Syntax: "Crystal")])));
        }
        else
        {
            child = Open(child.InsertControl(new("", details, "Box", "Frame", new(0, 0, 480, 160))));
            child = Band(child, "Details", "SectionBackColor", "If {line.amount} / {line.amount} = {?Limit} Then crRed Else crYellow");
        }
        var hidden = Band(child, "Details", "SectionSuppress", "{line.amount} = 0");
        object[] rows = [Row("Oslo", 10), Row("Rome", 0), Row("Bergen", 10)];
        var print = await PrintRows(hidden, rows, own: new { Word = "Oslo", Limit = 1 });
        if (content == "text") Assert.Equal("Alpha at Oslo* at Bergen Beta at Oslo* at Bergen", Text(print));
        else Assert.Equal("RRRR", Fills(print));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(child, rows, own: Own));
        Assert.StartsWith("Subreport Lines: ", error.Message);
        Assert.Contains(" on row 2 ", error.Message);
        Assert.EndsWith("Division by zero.", error.Message);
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

    // The stored design is shared. Only one of its two placements has a link.
    [Theory]
    [InlineData("First", false, "Number", "yes no")]
    [InlineData("Second", false, "Number", "no yes")]
    [InlineData("First", true, "Number", "yes no")]
    [InlineData("Second", true, "Number", "no yes")]
    [InlineData("First", false, "String", "yes no")]
    [InlineData("Second", true, "String", "no yes")]
    [InlineData("Both", false, "Number", "yes yes")]
    [InlineData("Neither", false, "Number", "no no")]
    [InlineData("First", false, "Number", "yes no", "empty field")]
    [InlineData("Second", true, "Number", "no yes", "empty field")]
    [InlineData("First", false, "Number", "no no", "unanswered")]
    [InlineData("Second", true, "Number", "no yes", "answered")]
    [InlineData("First", true, "Number", "yes yes", "inherited")]
    [InlineData("First", true, "Number", "no yes", "override")]
    [InlineData("First", false, "Number", "yes no", "replay")]
    [InlineData("Second", true, "Number", "no yes", "replay")]
    public async Task EachOpeningReadsOnlyItsOwnParameterLink(string linked, bool separate, string type, string expected, string source = "field")
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = type, Optional = true });
        const string answer = "If HasValue({?Cut}) Then \"yes\" Else \"no\"";
        var formula = "WhileReadingRecords; " + answer;
        if (source == "replay")
        {
            child = Open(child.SetScript(new("", "Remember", "Crystal", "String", "WhileReadingRecords; StringVar result := (" + answer + "); \"\"")));
            child = Place(child, "Details", "ReadField", "@Remember", "Formula", 6000);
            formula = "WhilePrintingRecords; StringVar result; result";
        }
        child = Place(Open(child.SetScript(new("", "Has", "Crystal", "String", formula))), "Details", "HasField", "@Has", "Formula", 4000);
        byte[] design = child.SaveDesign(new());
        var parent = Table("main");
        bool parameterLink = source is "answered" or "unanswered" or "override";
        if (parameterLink)
            parent = Parameter(parent, new() { Name = "ParentCut", Type = "Number" });
        if (source is "inherited" or "override")
            parent = Parameter(parent, new() { Name = "Cut", Type = "Number", Optional = true });
        string binding = type == "String" ? "main.city" : "main.amount";
        if (parameterLink) binding = "?ParentCut";
        int details = Section(parent, "Details");
        foreach (var (name, top) in new[] { ("First", 0), ("Second", 700) })
        {
            parent = Open(parent.InsertControl(new("", details, "Subreport", name, new(0, top, 11000, 600)) { ReportName = "Lines", Report = design }));
            if (linked == "Neither") continue;
            string id = parent.Layout.Sections[details].Objects.Single(o => o.Name == name).Id;
            parent = Open(parent.SetSubreportLink(new(id, "Cut", binding, "Add")));
        }
        var file = CrossTabFormulaTests.ShareSubreport(parent.SaveDesign(new()));
        if (linked is "First" or "Second")
        {
            var shared = Open(file);
            var other = shared.Layout.Sections[details].Objects.Single(o => o.Name != linked);
            file = shared.SetSubreportLink(new(other.Id, "Cut", null, "Remove"));
        }
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object?> { ["main.city"] = "North", ["main.amount"] = source is "empty field" or "replay" ? null : 10 } },
            parameters = source switch
            {
                "answered" => new { Word = "Oslo", Limit = 1, ParentCut = 0 },
                "inherited" or "override" => new { Word = "Oslo", Limit = 1, Cut = 0 },
                _ => Home
            },
            subreports = (separate ? new[] { "First", "Second" } : ["Lines"]).ToDictionary(name => name,
                name => new[] { new Dictionary<string, object> { ["line.city"] = name, ["line.amount"] = 5 } })
        });
        var print = await PrintedReport.RenderAsync(file, data);
        if (parameterLink && source != "answered")
            Assert.Contains("'ParentCut' is required and was not supplied", Assert.Single(print.Warnings), StringComparison.Ordinal);
        else Assert.Empty(print.Warnings);
        var words = expected.Split(' ');
        Assert.Equal(separate ? $"First {words[0]} Second {words[1]}" : $"Lines {words[0]} Lines {words[1]}", Text(print));
    }

    // A range is an answer for a parameter that takes a range, and one value is not.
    [Theory]
    [InlineData("Range", "Alpha Oslo Beta Oslo")]
    [InlineData("Discrete", "Alpha Oslo Rome Beta Oslo Rome")]
    public async Task HasValueOfARangeSeesTheAnswerOfTheMainReport(string kind, string expected)
    {
        ParameterDefinition Area(string valueKind) => new() { Name = "Area", Type = "String", ValueKind = valueKind };
        object answers = new { Word = "Oslo", Limit = 1, Area = kind == "Range" ? (object)new { lower = "Moss", upper = "Oslo" } : "Oslo" };
        var child = Open(Parameter(Child(), Area("Range")).SetScript(new("", "Has", "Crystal", "String", "If HasValue({?Area}) Then \"range\" Else \"none\"")));
        var main = Parameter(Table("main"), Area(kind));
        object[] rows = [Row("Oslo", 10), Row("Rome", -1)];
        Assert.Equal(expected, Text(await PrintRows(Select(child, "If HasValue({?Area}) Then {line.amount} > 0 Else True"), rows, main: main, answers: answers)));
        var shown = Place(child, "Report footer", "HasField", "@Has", "Formula", 0);
        shown = Format(shown, "HasField", "FontColor", "If HasValue({?Area}) Then crRed Else crBlack");
        Assert.EndsWith(kind == "Range" ? "Rome range*" : "Rome none", Text(await PrintRows(shown, rows, main: main, answers: answers)));
        // Nobody opened the subreport, and then somebody does.
        Assert.StartsWith("Alpha", Text(await PrintRows(shown, rows, main: main, answers: answers, onDemand: true)));
        Assert.EndsWith(kind == "Range" ? "Rome range*" : "Rome none", Text(await Opened(shown, rows, main, answers)));
    }

    // A subreport that nobody opened does not stop the print, whatever the main report's parameter with the same name takes.
    [Fact]
    public async Task AnAnswerOfAnotherTypeStopsNoPrint()
    {
        var child = Parameter(Child(), new() { Name = "Area", Type = "Number", AllowMultipleValues = true });
        var main = Open(Parameter(Table("main"), new() { Name = "Area", Type = "String" }).SetScript(new("", "Half", "Crystal", "Number", "{main.amount} / 2")));
        main = Open(main.InsertGroup(new("", "@Half", "Ascending", "main.amount")));
        var print = await PrintRows(child, [Row("Oslo", 10)], main: main, answers: new { Word = "Oslo", Limit = 1, Area = "Oslo" }, onDemand: true);
        Assert.Contains("Alpha", Text(print));
        Assert.Equal("Oslo", Text(await Opened(child, [Row("Oslo", 10)], main, new { Word = "Oslo", Limit = 1, Area = "Oslo" })));
    }

    // One record can have its own answer in the data. The others have the one of the main report.
    [Fact]
    public async Task ARecordWithoutItsOwnAnswerHasThatOfTheMainReport()
    {
        var child = Format(Place(Table("line"), "Details", "City", "line.city", null, 0), "City", "Suppress", "Not HasValue({?Limit})");
        var main = Open(Table("main").InsertControl(new("", Section(Table("main"), "Details"), "Subreport", "First", new(0, 0, 11000, 600)) { ReportName = "Lines", Report = child.SaveDesign(new()) }));
        object[] lines = [new { city = "Oslo" }, new Dictionary<string, object> { ["city"] = "Rome", ["?Limit"] = 1 }];
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object> { ["main.city"] = "Alpha", ["main.amount"] = 1, ["main.word"] = "Oslo" } }, parameters = Home,
            subreports = new { Lines = new { tables = new { line = lines } } }
        });
        Assert.Equal("Oslo Rome", Text(await PrintedReport.RenderAsync(main.SaveDesign(new()), data)));
    }

    // A formula can read the link only in HasValue. The check before the print leaves it out, so the opening has it.
    [Fact]
    public async Task ADivisionBehindHasValueOfALinkGivesItsMessage()
    {
        object[] rows = [Row("Oslo", 10), Row("Rome", 20)];
        var selected = Select(Child(), "{line.city} = {?Word} And (If HasValue({?Word}) Then 100 / ({line.amount} - 10) < 0 Else True)");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(selected, rows, linked: true));
        Assert.Equal("Subreport Lines: Record selection on row 1: Division by zero.", error.Message);
        var grouped = Change(Groups(Child(("Part", "Number", "{line.amount}")), "@Part"), "Part", "If HasValue({?Word}) Then 100 / ({line.amount} - 10) Else 0");
        grouped = Select(grouped, "{line.city} = {?Word}");
        error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(grouped, rows, linked: true));
        Assert.Equal("Subreport Lines: @Part on row 1: Division by zero.", error.Message);
    }

    // Nobody answers All, so the city decides, and the division is for a record of another parent.
    [Fact]
    public async Task AnUnansweredParameterBringsNoRecordOfAnotherParent()
    {
        var child = Select(Parameter(Child(), new() { Name = "All", Type = "Number", Optional = true }), "If HasValue({?All}) Then True Else (100 / {line.amount} > 0 And {line.city} = {?Word})");
        Assert.Equal("Alpha Oslo Beta Rome", Text(await PrintRows(child, [Row("Oslo", 10), Row("Rome", 20), Row("Bergen", 0)], linked: true)));
    }

    // An empty link has a value too, so these selections take every record, and the colour rule reaches them all.
    [Theory]
    [InlineData("HasValue({?Limit}) Or {line.city} = {?Word}")]
    [InlineData("If HasValue({?Limit}) Then {line.amount} > 0 Else {line.city} = {?Word}")]
    public async Task AnEmptyLinkInHasValueLeavesNoRecordOutOfTheRules(string selection)
    {
        var child = Select(Format(Child(), "City", "FontColor", "If {line.city} <> {?Word} Then crRed Else crBlack"), selection);
        var main = Table("main");
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "First", new(0, 0, 11000, 600)) { ReportName = "Lines", Report = child.SaveDesign(new()) }));
        string id = main.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "First").Id;
        foreach (var (parameter, field) in new[] { ("Word", "main.word"), ("Limit", "main.amount") }) main = Open(main.SetSubreportLink(new(id, parameter, field, "Add") { SelectData = false }));
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object?> { ["main.city"] = "Alpha", ["main.amount"] = null, ["main.word"] = "Oslo" } },
            subreports = new { Lines = new[] { Row("Oslo", 10), Row("Rome", 20) } }
        });
        Assert.Equal("Oslo Rome*", Text(await PrintedReport.RenderAsync(main.SaveDesign(new()), data)));
    }

    // The key of an opening holds every value that a formula can read.
    [Fact]
    public void OpeningsWithOtherValuesAreToldApart()
    {
        var definition = new ReportDefinition { Fields = [new ParameterField { Name = "A" }, new ParameterField { Name = "B" }] };
        var bound = JsonSerializer.SerializeToElement(new { });
        string Key(object a, object b) => SubreportAnswers.Key(definition, bound, new Dictionary<string, object?> { ["A"] = a, ["B"] = b, ["Note"] = "not of this subreport" });
        Assert.NotEqual(Key("Oslo\nB=x", "Rome"), Key("Oslo", "x\nB=Rome"));
        Assert.NotEqual(Key(double.PositiveInfinity, 1), Key(double.NegativeInfinity, 1));
        Assert.NotEqual(Key(new DateTime(2026, 1, 5, 9, 41, 30, 125), 1), Key(new DateTime(2026, 1, 5, 9, 41, 30, 875), 1));
        Assert.DoesNotContain("not of this subreport", Key(1, 2));
        Assert.False(SubreportAnswers.Takes(null, double.PositiveInfinity));
        // Long answers do not stay in memory for every opening.
        var openings = new SubreportAnswers.Openings<int>();
        var rows = new System.Data.DataTable();
        foreach (char c in "abc") openings.Add(rows, new string(c, 1_500_000), []);
        Assert.False(openings.TryGet(rows, new string('a', 1_500_000), out _));
        Assert.True(openings.TryGet(rows, new string('c', 1_500_000), out _));
        // Two openings of 10,000 records do stay, so a parent with two answers in turn calculates each of them once.
        openings = new();
        foreach (string key in new[] { "one", "two" }) openings.Add(rows, key, [.. Enumerable.Range(0, 10_000)]);
        Assert.True(openings.TryGet(rows, "one", out _));
    }

    [Theory]
    [InlineData("{line.amount} < {@Bound}", "{?Cut} * 2")]
    [InlineData("{@Pass}", "{?Cut} * 2")]
    [InlineData("{line.amount} < {@Bound}", "WhileReadingRecords; {?Cut} * 2")]
    [InlineData("{line.amount} < {@Bound}", "WhileReadingRecords; NumberVar n; n := n + 1; {?Cut} * 2 + n")]
    public async Task AnUnansweredParameterInASelectionFormulaNamesThePlacement(string selection, string expression)
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "Bound", "Crystal", "Number", expression)));
        child = Open(child.SetScript(new("", "Pass", "Crystal", "Boolean", "{line.amount} < {@Bound}")));
        child = Select(child, selection);
        object[] rows = [Row("Oslo", 10), Row("Rome", 40)];
        var missing = await PrintRows(child, rows);
        Assert.Equal("Alpha Beta", Text(missing));
        Assert.Equal("Subreport Lines: The record selection for 'First' needs 'Cut'. Add a parent link or supply 'Cut' for 'First' in subreportParameters.",
            Assert.Single(missing.Warnings));

        var supplied = await PrintRows(child, rows, own: new { Cut = 10 });
        Assert.Equal("Alpha Oslo Beta Oslo", Text(supplied));
        Assert.Empty(supplied.Warnings);
        var linked = await PrintRows(child, rows, linked: true);
        Assert.Equal("Alpha Beta Oslo", Text(linked));
        Assert.Empty(linked.Warnings);
        Assert.Empty((await PrintRows(child, [])).Warnings);
        Assert.Empty((await PrintRows(child, rows, onDemand: true)).Warnings);
        Assert.Empty((await PrintRows(Select(child, "{line.city} = {?Word} And " + selection), [Row("Bergen", 10)])).Warnings);
    }

    [Theory]
    [InlineData("If HasValue({?Cut}) Then {?Cut} Else 15")]
    [InlineData("If HasValue({?Cut}) Then {?Cut} Else 0", "Alpha Beta")]
    [InlineData("Local NumberVar v; If HasValue({?Cut}) Then {?Cut} Else 0", "Alpha Beta")]
    [InlineData("Dim v As Number\nIf HasValue({?Cut}) Then\nFormula = {?Cut}\nElse\nFormula = 0\nEnd If", "Alpha Beta", "Basic")]
    [InlineData("If HasValue({?Cut}) Then\nFormula = {?Cut}\nElse\nFormula = 0\nEnd If", "Alpha Beta", "Basic")]
    [InlineData("If HasValue({?Cut}) Then {?Cut} Else If {line.city} StartsWith \"X\" Then 15 Else 0", "Alpha Beta")]
    [InlineData("15 // {?Cut}")]
    [InlineData("If {line.amount} > 50 Then {?Cut} Else 15")]
    [InlineData("WhileReadingRecords; NumberVar n; n := n + 1; If n > 5 Then {?Cut} Else 0", "Alpha Beta")]
    [InlineData("If \"{?Cut}\" = \"X\" Then 0 Else 15")]
    public async Task SelectionIgnoresParametersTheFormulaDoesNotRead(string expression, string expected = "Alpha Oslo Beta Oslo", string syntax = "Crystal")
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "Bound", syntax, "Number", expression)));
        var print = await PrintRows(Select(child, "{line.amount} < {@Bound}"), [Row("Oslo", 10), Row("Rome", 40)]);
        Assert.Equal(expected, Text(print));
        Assert.Empty(print.Warnings);
        var empty = await PrintRows(Select(child, "{line.amount} < {@Bound}"), [Row("Rome", 40)]);
        Assert.Equal("Alpha Beta", Text(empty));
        Assert.Empty(empty.Warnings);
    }

    [Theory]
    [InlineData("{line.city} = \"Bergen\" And {line.amount} < {@Bound}", "WhileReadingRecords; {?Cut} * 2")]
    [InlineData("{line.city} = {?Word} And {line.amount} < {@Bound}", "WhileReadingRecords; NumberVar n; n := n + 1; If {line.city} = \"Rome\" Then {?Cut} Else 0")]
    public async Task SelectionIgnoresParametersReadOnlyForExcludedRows(string selection, string expression)
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "Bound", "Crystal", "Number", expression)));
        var print = await PrintRows(Select(child, selection), [Row("Oslo", 10), Row("Rome", 40)]);
        Assert.Equal("Alpha Beta", Text(print));
        Assert.Empty(print.Warnings);
    }

    [Theory]
    [InlineData("{line.amount} < {@Bound}", "WhileReadingRecords; NumberVar n; n := n + 1; {@Inner} + n", true)]
    [InlineData("{line.amount} < {@Bound}", "WhileReadingRecords; NumberVar n; n := n + 1; If n > 5 Then {@Inner} Else 0", false)]
    [InlineData("{@Bound} > 0 And {line.amount} < {@Inner}", "WhileReadingRecords; NumberVar n; n := n + 1; n", true)]
    [InlineData("{@Bound} > 5 And {line.amount} < {@Inner}", "WhileReadingRecords; NumberVar n; n := n + 1; n", false)]
    public async Task ASelectionThroughReadFormulasFollowsTheTakenBranch(string selection, string expression, bool needsCut)
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "Inner", "Crystal", "Number", "WhileReadingRecords; {?Cut} * 2")));
        child = Open(child.SetScript(new("", "Bound", "Crystal", "Number", expression)));
        var print = await PrintRows(Select(child, selection), [Row("Oslo", 10), Row("Rome", 40)]);
        Assert.Equal("Alpha Beta", Text(print));
        if (needsCut) Assert.Contains("needs 'Cut'", Assert.Single(print.Warnings));
        else Assert.Empty(print.Warnings);
    }

    [Theory]
    [InlineData("If {line.amount} < 20 Then b := 5; If {line.amount} < 20 Then {?Cut} Else b")]
    [InlineData("If {line.amount} < 20 Then b := {?Cut} Else b := 0; b")]
    [InlineData("If {line.amount} < 20 Then b := {?Cut} Else If {line.amount} > 20 Then b := 5; b")]
    [InlineData("WhileReadingRecords\nGlobal b As Number\nIf {line.amount} < 20 Then\nb = {?Cut}\nElseIf {line.amount} > 20 Then\nb = 5\nEnd If\nFormula = b", "Basic")]
    public async Task ASelectionCanUseAnAnswerStoredIndependentlyOfTheParameter(string expression, string syntax = "Crystal")
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "Bound", syntax, "Number",
            syntax == "Basic" ? expression : "WhileReadingRecords; NumberVar b; " + expression)));
        var print = await PrintRows(Select(child, "{line.amount} > 20 And {line.amount} < {@Bound}"),
            [Row("Oslo", 10), Row("Rome", 40)]);
        Assert.Equal("Alpha Beta", Text(print));
        Assert.Empty(print.Warnings);
    }

    [Fact]
    public async Task ASelectionCanUseAnAnswerAfterComparingACalculatedDate()
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "StartDay", "Crystal", "Date", "WhileReadingRecords; Date(2026, 1, 1)")));
        child = Open(child.SetScript(new("", "Bound", "Crystal", "Number", "WhileReadingRecords; {?Cut} * 2")));
        var print = await PrintRows(Select(child, "Date(2026, 1, 2) >= {@StartDay} And {line.amount} < {@Bound}"), [Row("Oslo", 10)]);
        Assert.Equal("Alpha Beta", Text(print));
        Assert.Contains("needs 'Cut'", Assert.Single(print.Warnings));
    }

    [Fact]
    public async Task ASelectionCanUseAnAnswerSuppliedForTheFormula()
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "Bound", "Crystal", "Number", "WhileReadingRecords; {?Cut} * 2")));
        var print = await PrintRows(Select(child, "{line.amount} < {@Bound}"),
            [new Dictionary<string, object> { ["line.city"] = "Oslo", ["line.amount"] = 40, ["@Bound"] = 5 }]);
        Assert.Equal("Alpha Beta", Text(print));
        Assert.Empty(print.Warnings);
    }

    [Theory]
    [InlineData("Number", "NumberVar b; If {line.amount} < 20 Then b := {?Cut}; b", "{line.amount} > 20 And {line.amount} < {@Bound}")]
    [InlineData("Number", "NumberVar b; Local NumberVar saved; saved := b; If {line.amount} < 20 Then b := {?Cut} Else b := 0; saved", "{line.amount} > 20 And {line.amount} < {@Bound}")]
    [InlineData("Number", "NumberVar prior; NumberVar current; prior := current; If {line.amount} < 20 Then current := {?Cut} Else current := {line.amount}; prior", "{line.amount} > 20 And {line.amount} < {@Bound}")]
    [InlineData("Boolean", "BooleanVar ok; If {line.amount} < 20 Then ok := {line.amount} < {?Cut}; ok", "{line.amount} > 20 And {@Bound}")]
    public async Task ASelectionCanUseAnAnswerStoredByAnEarlierCalculation(string type, string expr, string selection)
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "Bound", "Crystal", type, "WhileReadingRecords; " + expr)));
        object[] rows = [Row("Oslo", 10), Row("Rome", 40)];
        child = Select(child, selection);
        var print = await PrintRows(child, rows);
        var supplied = await PrintRows(child, rows, own: new { Cut = 100 });
        Assert.Equal("Alpha Beta", Text(print));
        Assert.Contains("Rome", Text(supplied));
        Assert.Empty(supplied.Warnings);
        Assert.Contains("needs 'Cut'", Assert.Single(print.Warnings));
    }

    [Theory]
    [InlineData("{@Counter} + {?Cut}", true)]
    [InlineData("If {@Counter} > 5 Then {?Cut} Else 0", false)]
    public async Task ASelectionFormulaCanUseAPreviouslyCalculatedCounter(string expression, bool needsCut)
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "Counter", "Crystal", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n")));
        child = Open(child.SetScript(new("", "Bound", "Crystal", "Number", expression)));
        var print = await PrintRows(Select(child, "{line.amount} < {@Bound}"), [Row("Oslo", 10), Row("Rome", 40)]);
        Assert.Equal("Alpha Beta", Text(print));
        if (needsCut) Assert.Contains("needs 'Cut'", Assert.Single(print.Warnings));
        else Assert.Empty(print.Warnings);
    }

    [Theory]
    [InlineData("Pm-parent.amount")]
    [InlineData("Cut.amount")]
    public async Task AnUnqualifiedColumnIsNoAnswerForADottedParameter(string name)
    {
        var child = Parameter(Child(), new() { Name = name, Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "Bound", "Crystal", "Number", "{?" + name + "} * 2")));
        var main = Open(ReportDocument.CreateFromTable("main", [new("city", TableColumnType.Text)]));
        var print = await PrintRows(Select(child, "{line.amount} < {@Bound}"),
            [new Dictionary<string, object> { ["city"] = "Rome", ["amount"] = 40 }], main: main, answers: new { });
        Assert.Equal("Alpha Beta", Text(print));
        Assert.Contains(name, Assert.Single(print.Warnings));
    }

    [Fact]
    public async Task ABlankSectionStillReportsAMissingSelectionAnswer()
    {
        var child = Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "Bound", "Crystal", "Number", "{?Cut} * 2")));
        var main = Place(Table("main"), "Report header", "Name", "main.city", null, 0);
        int details = Section(main, "Details");
        main = Open(main.InsertControl(new("", details, "Subreport", "First", new(0, 0, 11000, 600))
            { ReportName = "Lines", Report = Select(child, "{line.amount} < {@Bound}").SaveDesign(new()) }));
        main = Open(main.SetObjectFormat(new(new("", Section: details), [new("SuppressBlankSection", "true")])));
        var sub = main.Layout.Sections[details].Objects.Single(o => o.Name == "First");
        var file = main.SetObjectFormat(new(new("", sub.FormatIndex!.Value) { FormatDialog = true }, [new("SuppressBlankSubreport", "true")]));
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object> { ["main.city"] = "Alpha", ["main.amount"] = 1, ["main.word"] = "Oslo" } },
            parameters = Home, subreports = new { Lines = new[] { Row("Rome", 40) } }
        });
        var print = await PrintedReport.RenderAsync(file, data);
        Assert.Contains("needs 'Cut'", Assert.Single(print.Warnings));
    }

    [Fact]
    public async Task TheSelectionNamesOnlyTheAnswerThatItReads()
    {
        var child = Parameter(Parameter(Child(), new() { Name = "Cut", Type = "Number", Optional = true }),
            new() { Name = "Other", Type = "Number", Optional = true });
        child = Open(child.SetScript(new("", "Bound", "Crystal", "Number", "If {line.amount} > 50 Then {?Cut} Else {?Other}")));
        var print = await PrintRows(Select(child, "{line.amount} < {@Bound}"), [Row("Rome", 40)]);
        Assert.Equal("Alpha Beta", Text(print));
        Assert.Contains("The record selection for 'First' needs 'Other'", Assert.Single(print.Warnings));
    }

    [Fact]
    public async Task ASelectionFormulaNeedsACompatibleAnswer()
    {
        var limit = Select(Child(("Bound", "Number", "{?Limit} * 2")), "{line.amount} < {@Bound}");
        var print = await PrintRows(limit, [Row("Oslo", 10)]);
        Assert.Equal("Alpha Beta", Text(print));
        Assert.Empty(print.Warnings);

        var main = Parameter(Open(ReportDocument.CreateFromTable("main", [new("city", TableColumnType.Text)])),
            new() { Name = "Limit", Type = "String" });
        var wrong = await PrintRows(limit, [Row("Oslo", 10)], main: main, answers: new { Limit = "East" });
        Assert.Contains("The record selection for 'First' needs 'Limit'", Assert.Single(wrong.Warnings));
    }

    // A text is no answer for a number. The report engine stopped there, and the print ended after the first record.
    [Theory]
    [InlineData("Number")]
    [InlineData("Boolean")]
    [InlineData("Date")]
    public async Task ATextIsNoAnswerForAnotherType(string type)
    {
        var child = Parameter(Child(), new() { Name = "Area", Type = type, Optional = true });
        child = Open(child.SetScript(new("", "Has", "Crystal", "String", "If HasValue({?Area}) Then \"yes\" Else \"no\"")));
        child = Select(Place(child, "Report footer", "HasField", "@Has", "Formula", 0), "If HasValue({?Area}) Then {line.amount} > 0 Else True");
        var main = Parameter(Table("main"), new() { Name = "Area", Type = "String" });
        var answers = new { Word = "Oslo", Limit = 1, Area = "Oslo" };
        // A selection that needs the value cannot do without it.
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintRows(Select(child, "{?Area} = {?Area} And {line.city} = \"Rome\""), [Row("Oslo", 10), Row("Rome", -1)], main: main, answers: answers));
        Assert.Equal("Subreport Lines: The record selection for 'First' needs 'Area'. Add a parent link or supply 'Area' for 'First' in subreportParameters.", error.Message);
        Assert.Equal("Alpha Oslo Rome no Beta Oslo Rome no", Text(await PrintRows(child, [Row("Oslo", 10), Row("Rome", -1)], main: main, answers: answers)));
        // A subreport in a hidden section needs nothing.
        var hidden = Band(Place(main, "Details", "Name", "main.city", null, 0), "Report footer", "SectionSuppress", "True");
        hidden = Open(hidden.InsertControl(new("", Section(hidden, "Report footer"), "Subreport", "First", new(0, 0, 11000, 600)) { ReportName = "Lines", Report = Select(child, "{?Area} = {?Area}").SaveDesign(new()) }));
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object> { ["main.city"] = "Alpha", ["main.amount"] = 1, ["main.word"] = "Oslo" } }, parameters = answers,
            subreports = new Dictionary<string, object> { ["Lines"] = new[] { Row("Oslo", 10) } }
        });
        Assert.Equal("Alpha", Text(await PrintedReport.RenderAsync(hidden.SaveDesign(new()), data)));
    }

    // The report engine converts the value of a link. It writes a failure in its log and ends the print there. The editor makes no such link.
    [Fact]
    public async Task ALinkOfAnotherTypeStopsThePrint()
    {
        var main = Place(Table("main"), "Details", "Name", "main.city", null, 0);
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "First", new(0, 300, 11000, 600)) { ReportName = "Lines", Report = Child().SaveDesign(new()) }));
        using var file = new MemoryStream(main.SaveDesign(new()));
        var report = RptParser.Parse(file).Report!;
        PrintData.Descendants(report).Single().Links["Limit"] = "main.city";
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object> { ["main.city"] = "Alpha", ["main.amount"] = 1 } }, subreports = new { Lines = new[] { Row("Oslo", 10) } }
        });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ModelPrinter.RenderAsync(report, PrintData.Read(data, report), new HashSet<string>()));
        Assert.StartsWith("The print engine stopped before the end of the report. Unable to convert 'Alpha' to Double", error.Message);
    }

    // One date of the main report is an answer for a list and for a range of discrete values.
    [Theory]
    [InlineData("Date", "2026-01-15", "CDate(2026, 1, 15)")]
    [InlineData("Number", 15, "15")]
    [InlineData("Time", "10:30:00", "Time(10, 30, 0)")]
    public async Task OneValueOfTheMainReportIsAListInTheSubreport(string type, object answer, string value)
    {
        var child = Parameter(Child(), new() { Name = "Area", Type = type, AllowMultipleValues = true });
        child = Open(child.SetScript(new("", "Has", "Crystal", "String", $"WhileReadingRecords; If {value} In {{?Area}} Then \"in\" Else \"out\"")));
        child = Format(Place(child, "Report footer", "HasField", "@Has", "Formula", 0), "HasField", "FontColor", $"If {value} In {{?Area}} Then crRed Else crBlack");
        var main = Parameter(Table("main"), new() { Name = "Area", Type = type });
        var answers = new { Word = "Oslo", Limit = 1, Area = answer };
        Assert.Equal("Alpha Oslo in* Beta Oslo in*", Text(await PrintRows(child, [Row("Oslo", 10)], main: main, answers: answers)));
        Assert.Equal("Oslo in*", Text(await Opened(child, [Row("Oslo", 10)], main, answers)));
    }

    // A format in the printed order takes the date as it was too.
    [Theory]
    [InlineData("Date", "2026-01-15", "CDate(2026, 1, 15)")]
    [InlineData("Time", "10:30:00", "Time(10, 30, 0)")]
    public async Task OneMomentOfTheMainReportStandsBesideARecordNumber(string type, string answer, string value)
    {
        var child = Parameter(Child(), new() { Name = "Area", Type = type, AllowMultipleValues = true });
        child = Open(child.SetScript(new("", "Has", "Crystal", "String", $"WhileReadingRecords; If {value} In {{?Area}} Then \"in\" Else \"out\"")));
        child = Band(Place(child, "Report footer", "HasField", "@Has", "Formula", 0), "Details", "SectionSuppress", "RecordNumber = 2");
        var main = Parameter(Table("main"), new() { Name = "Area", Type = type });
        Assert.Equal("Alpha Oslo in Beta Oslo in", Text(await PrintRows(child, [Row("Oslo", 10), Row("Rome", 20)], main: main, answers: new { Word = "Oslo", Limit = 1, Area = answer })));
    }

    // The group selection takes the date as it was, also after a read pass.
    [Fact]
    public async Task OneDateOfTheMainReportSelectsGroups()
    {
        var child = Child(("Day", "Date", "CDate(2026, 1, {line.amount})"), ("Count", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n"));
        child = Place(Parameter(child, new() { Name = "Area", Type = "Date", AllowMultipleValues = true }), "Details", "CountField", "@Count", "Formula", 4000);
        child = Select(Groups(child, "line.city"), "Maximum({@Day}, {line.city}) = {?Area}", "Group selection");
        var main = Parameter(Table("main"), new() { Name = "Area", Type = "Date" });
        Assert.Equal("Alpha Oslo Oslo Beta Oslo Oslo", Text(await PrintRows(child, [Row("Oslo", 15), Row("Rome", 16)], main: main, answers: new { Word = "Oslo", Limit = 1, Area = "2026-01-15" })));
    }

    // Without a read pass the formula engine checks the items of the list.
    [Theory]
    [InlineData("Date", "2026-01-15", "Date(2026, 1, 15)")]
    [InlineData("Time", "10:30:00", "Time(10, 30, 0)")]
    [InlineData("DateTime", "2026-01-15T00:00:00", "DateTime(2026, 1, 15, 0, 0, 0)")]
    public async Task OneMomentOfTheMainReportIsAnItemOfTheList(string type, string answer, string value)
    {
        var child = Groups(Parameter(Child(), new() { Name = "Area", Type = type, AllowMultipleValues = true }), "line.city");
        var main = Parameter(Table("main"), new() { Name = "Area", Type = type });
        var answers = new { Word = "Oslo", Limit = 1, Area = answer };
        object[] rows = [Row("Oslo", 15), Row("Rome", 16)];
        var selected = Select(child, value + " In {?Area} And Maximum({line.amount}, {line.city}) = 15", "Group selection");
        Assert.Equal("Alpha Oslo Oslo Beta Oslo Oslo", Text(await PrintRows(selected, rows, main: main, answers: answers)));
        var hidden = Band(child, "Details", "SectionSuppress", "GroupNumber = 2");
        Assert.Equal("Alpha Oslo Oslo Rome Beta Oslo Oslo Rome", Text(await PrintRows(hidden, rows, main: main, answers: answers)));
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

    // Two places have the limits 100 and 220 of their own. The sums are Bergen 200, Oslo 15, Rome 40 and 255 in all.
    [Fact]
    public async Task EachPlaceOfACrossTabHasItsOwnValue()
    {
        var main = Place(Table("main"), "Details", "Name", "main.city", null, 0);
        byte[] stored = Grid("If CurrentFieldValue > {?Limit} Then crRed Else crBlue").SaveDesign(new());
        foreach (var (name, top) in new[] { ("First", 300), ("Second", 1000) })
            main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", name, new(0, top, 11000, 600)) { ReportName = "Lines", Report = stored }));
        var rows = Lines.Select(l => Row(l.City, l.Amount, "w")).ToArray();
        var print = await PrintedReport.RenderAsync(CrossTabFormulaTests.ShareSubreport(main.SaveDesign(new())), JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = new[] { new Dictionary<string, object> { ["main.city"] = "Alpha", ["main.amount"] = 1, ["main.word"] = "Oslo" } }, ["parameters"] = Home,
            ["subreports"] = new Dictionary<string, object> { ["First"] = rows, ["Second"] = rows },
            ["subreportParameters"] = new Dictionary<string, object> { ["First"] = new { Word = "w", Limit = 100 }, ["Second"] = new { Word = "w", Limit = 220 } }
        }));
        using var pdf = PdfDocument.Open(print.Pdf);
        var red = pdf.GetPages().SelectMany(p => p.GetWords().OrderByDescending(w => Math.Round(w.BoundingBox.Bottom)).ThenBy(w => w.BoundingBox.Left)).Where(w => w.Letters[0].Color.ToRGBValues() is (1, 0, 0));
        Assert.Equal("200.00 200.00 255.00 255.00 255.00 255.00", string.Join(" ", red.Select(w => w.Text)));
    }

    // The cross-tab in the report header reads the first record, which is number 1 in every opening.
    [Theory]
    [InlineData("alone")]
    [InlineData("linked")]
    public async Task ACrossTabCellReadsACounterOfTheReadPass(string place)
    {
        var grid = Open(Grid("If CurrentFieldValue > 0 Then crRed Else crBlue").SetScript(new("", "Count", "Crystal", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n")));
        foreach (int index in grid.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.GridId != null && o.Kind == "Field" && o.FormatIndex != null && o.Binding is not ("line.city" or "line.word")).Select(o => o.FormatIndex!.Value).ToArray())
            grid = Open(grid.SetObjectFormat(new(new("", index), [new("FontColor", Formula: "If {@Count} = 1 Then crRed Else crBlue")])));
        var print = await Print(grid, place, own: Own);
        using var pdf = PdfDocument.Open(print.Pdf);
        var numbers = pdf.GetPages().SelectMany(p => p.GetWords()).Where(w => w.Text.EndsWith(".00", StringComparison.Ordinal)).ToArray();
        Assert.Equal(16, numbers.Length);
        Assert.All(numbers, w => Assert.Equal((1d, 0d, 0d), w.Letters[0].Color.ToRGBValues()));
    }

    [Fact]
    public async Task ACrossTabFormatThatFailsGivesAWarning()
    {
        var print = await Print(Grid("If CurrentFieldValue / ({?Limit} - 15) > 1 Then crRed Else crBlue"), "linked");
        Assert.Equal("Subreport Lines: a cross-tab cell keeps its stored FontColor, because the formula \"If CurrentFieldValue / ({?Limit} - 15) > 1 Then crRed Else crBlue\" fails: Division by zero.",
            Assert.Single(print.Warnings));
    }

    // The table has a column for the answer of the second record, and the first record has none.
    [Fact]
    public async Task ACrossTabTakesTheAnswerOfTheMainReportBesideOneOfARecord()
    {
        var second = Row("Rome", 40);
        second["?Limit"] = 1;
        Assert.Equal(Text(await PrintRows(Grid("crRed"), [Row("Oslo", 10), Row("Rome", 40)])), Text(await PrintRows(Grid("If HasValue({?Limit}) Then crRed Else crBlue"), [Row("Oslo", 10), second])));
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
