using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class ReportBandPaginationTests
{
    private static ReportDocument Table() =>
        Place(Open(ReportDocument.CreateFromTable("line", [new("item", TableColumnType.Text), new("code", TableColumnType.Text)])), "Details", "Item", "line.item", null, 0);

    private static TextObject Caption(string text) => new() { Name = text, Text = text, Bounds = new(3000, 0, 1500, 240) };

    private static ReportDefinition Report(bool grouped = false)
    {
        var doc = Table();
        if (grouped) doc = Open(doc.InsertGroup(new("", "line.item", "Ascending")));
        using var input = new MemoryStream(doc.SaveDesign(new()));
        var report = RptParser.Parse(input).Report!;
        report.Sections.Single(s => s.Type == SectionType.Details).HeightTwips = 4000;
        report.Sections[report.Sections.FindIndex(s => s.Type == SectionType.ReportFooter)] = new()
            { Type = SectionType.ReportFooter, HeightTwips = 6000, Objects = [Caption("Signoff")] };
        if (grouped)
        {
            var group = report.Groups.Single();
            group.RepeatGroupHeader = true;
            group.KeepTogether = true;
            report.Sections[report.Sections.FindIndex(s => s.Type == SectionType.GroupHeader)] = new()
                { Type = SectionType.GroupHeader, RepeatGroupHeader = true, HeightTwips = 300, Objects = [Caption("Heading")] };
        }
        return report;
    }

    private static async Task<string[]> Pages(ReportDefinition report, params string[] items)
    {
        var data = JsonSerializer.SerializeToElement(new { rows = items.Select(name => new Dictionary<string, string> { ["line.item"] = name, ["line.code"] = "a" }) });
        var print = await ModelPrinter.RenderAsync(report, PrintData.Read(data, report), new HashSet<string>());
        using var pdf = PdfDocument.Open(print.Pdf);
        return pdf.GetPages().Select(p => string.Join(" ", p.GetWords().Select(w => w.Text))).ToArray();
    }

    [Theory]
    [InlineData("multiple")]
    [InlineData("formula")]
    [InlineData("blank")]
    [InlineData("suppress")]
    public async Task AnExplicitFooterBreakOnlyStartsOnePage(string kind)
    {
        var report = Report();
        int f = report.Sections.FindIndex(s => s.Type == SectionType.ReportFooter);
        report.Sections[f] = new()
        {
            Type = SectionType.ReportFooter, HeightTwips = 6000, Objects = [Caption("Signoff")],
            NewPageBefore = kind != "formula", NewPageBeforeFormula = kind == "formula" ? "{line.item} = \"Pear\"" : null,
            SuppressBlank = kind == "blank", SuppressFormula = kind == "suppress" ? "{line.item} = \"Plum\"" : null
        };
        if (kind == "multiple") report.Sections.Insert(f + 1, new() { Type = SectionType.ReportFooter, HeightTwips = 300, Objects = [Caption("End")] });
        Assert.Equal(["Pear Pear Pear", kind == "multiple" ? "Signoff End" : "Signoff"], await Pages(report, "Pear", "Pear", "Pear"));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("field")]
    [InlineData("blank")]
    [InlineData("two")]
    [InlineData("visible")]
    public async Task AFooterBreakStaysAfterTheLastVisibleSection(string kind)
    {
        var report = Report();
        int f = report.Sections.FindIndex(s => s.Type == SectionType.ReportFooter);
        report.Sections[f] = new()
        {
            Type = SectionType.ReportFooter, HeightTwips = 300, Objects = kind == "blank" ? [] : [Caption("First")],
            SuppressBlank = kind == "blank", SuppressFormula = kind switch
            {
                "field" or "visible" => "{line.item} = \"Pear\"", "blank" => null, _ => "true"
            }
        };
        if (kind == "two") report.Sections.Insert(++f, new()
            { Type = SectionType.ReportFooter, HeightTwips = 300, SuppressFormula = "true", Objects = [Caption("Second")] });
        report.Sections.Insert(f + 1, new()
            { Type = SectionType.ReportFooter, HeightTwips = 6000, NewPageBefore = true, Objects = [Caption("Signoff")] });
        if (kind == "visible") Assert.Equal(["Pear Pear Plum", "First", "Signoff"], await Pages(report, "Pear", "Pear", "Plum"));
        else if (kind == "field") Assert.Equal(["Plum Plum Pear", "Signoff"], await Pages(report, "Plum", "Plum", "Pear"));
        else Assert.Equal(["Pear Pear Pear", "Signoff"], await Pages(report, "Pear", "Pear", "Pear"));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("suppressed")]
    [InlineData("hidden")]
    [InlineData("conditional")]
    [InlineData("whitespace")]
    [InlineData("multiple")]
    [InlineData("disabled")]
    [InlineData("visible")]
    [InlineData("mixed")]
    public async Task AnEmptySectionBeforeTheSignoffDoesNotTakeAWholePage(string kind)
    {
        var report = Report();
        int f = report.Sections.FindIndex(s => s.Type == SectionType.ReportFooter);
        var first = new TextObject
        {
            Name = "First", Text = kind == "whitespace" ? " " : "First", Bounds = new(0, 0, 1500, 240),
            SuppressFormula = kind switch
            {
                "conditional" or "visible" => "{line.item} = \"Pear\"", "whitespace" => null, _ => "true"
            }
        };
        report.Sections[f] = new()
        {
            Type = SectionType.ReportFooter, HeightTwips = 300,
            NewPageBeforeFormula = kind == "disabled" ? "{line.item} = \"Plum\"" : null,
            SuppressBlank = kind == "suppressed", Objects = kind switch
            {
                "empty" or "multiple" or "disabled" => [], "mixed" => [first, Caption("Extra")], _ => [first]
            }
        };
        if (kind == "multiple") report.Sections.Insert(++f, new() { Type = SectionType.ReportFooter, HeightTwips = 300 });
        report.Sections.Insert(f + 1, new()
            { Type = SectionType.ReportFooter, HeightTwips = 6000, NewPageBefore = true, Objects = [Caption("Signoff")] });
        if (kind == "visible") Assert.Equal(["Pear Pear Plum", "First", "Signoff"], await Pages(report, "Pear", "Pear", "Plum"));
        else if (kind == "mixed") Assert.Equal(["Pear Pear Pear", "Extra", "Signoff"], await Pages(report, "Pear", "Pear", "Pear"));
        else Assert.Equal(["Pear Pear Pear", "Signoff"], await Pages(report, "Pear", "Pear", "Pear"));
    }

    [Theory]
    [InlineData("clock")]
    [InlineData("names")]
    [InlineData("display")]
    [InlineData("border")]
    [InlineData("shadow")]
    public async Task AFooterWhoseContentsAreFilledAtPrintTimeStaysWithItsLastRecord(string kind)
    {
        const string end = "Report footer";
        var doc = Table();
        if (kind == "names")
        {
            doc = Open(doc.SetScript(new("", "WriteName", "Crystal", "String",
                "WhilePrintingRecords; Shared StringVar names; names := \"Orchard\"; \"\"")));
            doc = Place(doc, "Details", "SetName", "@WriteName", "Formula", 2800);
        }
        if (kind is "names" or "clock")
            doc = Formula(doc, "String", kind == "names"
                ? "WhilePrintingRecords; Shared StringVar names; names"
                : "WhilePrintingRecords; \"Printed \" & ToText(CurrentDate)", section: end);
        else
        {
            doc = kind == "display" ? Place(doc, end, "Notice", "line.code", null, 0)
                : Open(doc.InsertControl(new("", Section(doc, end), "Text", "Notice", new(0, 0, 1800, 240), " ")));
            int site = doc.Layout.Sections[Section(doc, end)].Objects.Single(o => o.Name == "Notice").FormatIndex!.Value;
            var (key, rule) = kind switch
            {
                "display" => ("DisplayString", "If {line.code} = \"\" Then \"None\" Else {line.code}"),
                "border" => ("BottomLine", "If {line.item} = \"Pear\" Then crSingleLine Else crNoLine"),
                _ => ("DropShadow", "{line.item} = \"Pear\"")
            };
            doc = Open(doc.SetObjectFormat(new(new("", site), [new(key, Formula: rule, Syntax: "Crystal")])));
        }

        // Add a second report footer without changing the first one's saved formatting.
        using var input = new MemoryStream(doc.SaveDesign(new()));
        var report = RptParser.Parse(input).Report!;
        report.Sections.Single(s => s.Type == SectionType.Details).HeightTwips = 4000;
        int f = report.Sections.FindIndex(s => s.Type == SectionType.ReportFooter);
        report.Sections[f].HeightTwips = 300;
        report.Sections.Insert(f + 1, new()
            { Type = SectionType.ReportFooter, HeightTwips = 6000, NewPageBefore = true, Objects = [Caption("Signoff")] });
        var sections = doc.Layout.Sections.Select(s => s.FileIndex > f ? s with { FileIndex = s.FileIndex + 1 } : s).ToList();
        sections.Insert(Section(doc, end) + 1, new("Report footer b", 6000, false, []) { FileIndex = f + 1 });
        var layout = doc.Layout with { Sections = sections };
        var data = JsonSerializer.SerializeToElement(new { rows = Enumerable.Repeat(
            new Dictionary<string, string> { ["line.item"] = "Pear", ["line.code"] = "" }, 3) });
        var originals = new Dictionary<System.Data.DataRow, JsonElement>();
        var bindings = PrintData.Read(data, report, originals);
        var clock = new PrintClock(new(2030, 3, 2), new(9, 45, 0), new(2030, 3, 2, 9, 45, 0));
        var scripts = PrintScripts.Configure(report, layout, false);
        PrintRecordFormulas.Apply(report, layout, bindings, originals, clock, scripts);
        var formats = PrintConditionalFormats.Apply(report, layout, bindings, originals, clock);
        var print = await ModelPrinter.RenderAsync(report, bindings, new HashSet<string>(), formats, clock, layout);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var pages = pdf.GetPages().Select(p => p.GetWords().Select(w => w.Text).ToArray()).ToArray();
        Assert.Equal(3, pages.Length);
        Assert.Equal(["Pear", "Pear"], pages[0]);
        Assert.Contains("Pear", pages[1]);
        Assert.Equal(["Signoff"], pages[2]);
        if (kind is "border" or "shadow")
            Assert.Equal(kind == "border" ? 1 : 2, pdf.GetPage(2).Paths.Count - pdf.GetPage(1).Paths.Count);
        else Assert.Contains(kind switch { "clock" => "Printed", "names" => "Orchard", _ => "None" }, pages[1]);
    }

    [Theory]
    [InlineData(4000)]
    [InlineData(5000)]
    [InlineData(6000)]
    public async Task AKeptFinalGroupPrintsItsHeadingOnThePageItMovesTo(int height)
    {
        var report = Report(true);
        report.Sections.Single(s => s.Type == SectionType.Details).HeightTwips = height;
        var pages = await Pages(report, "Pear", "Pear", "Plum", "Plum");
        Assert.Equal(["Heading Pear Pear", "Heading Plum Plum", "Signoff"], pages);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task AHiddenSubtotalEndsTheRepeatedHeadingAfterContinuedDetails(int limit)
    {
        var report = Report(true);
        int details = report.Sections.FindIndex(s => s.Type == SectionType.Details);
        var fields = report.Sections[details].Objects;
        fields[0].Format = fields[0].Format with { CanGrow = limit == 0 };
        report.Sections[details] = new() { Type = SectionType.Details, HeightTwips = 4000, NewPageAfterRecords = limit, Objects = fields };
        report.Sections[report.Sections.FindIndex(s => s.Type == SectionType.GroupFooter)] = new()
            { Type = SectionType.GroupFooter, HeightTwips = 300, Suppress = true, Objects = [Caption("Subtotal")] };
        var pages = await Pages(report, "Pear", "Pear", "Pear", "Pear", "Pear", "Pear");
        Assert.Equal(["Heading Pear Pear Pear", "Heading Pear Pear Pear", "Signoff"], pages);
    }

    [Theory]
    [InlineData("Pear")]
    [InlineData("Plum")]
    public async Task AnInitiallySuppressedHeadingCannotOpenAFooterPage(string lastItem)
    {
        var report = Report(true);
        report.Sections[report.Sections.FindIndex(s => s.Type == SectionType.GroupHeader)] = new()
        {
            Type = SectionType.GroupHeader, RepeatGroupHeader = true, HeightTwips = 300,
            SuppressFormula = "PageNumber = 1", Objects = [Caption("Heading")]
        };
        var pages = await Pages(report, "Pear", lastItem, lastItem);
        Assert.Equal([$"Pear {lastItem} {lastItem}", "Signoff"], pages);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 0)]
    public async Task AdjacentBreaksAroundHiddenDetailsDoNotAddABlankPageOrDuplicateTheTitle(bool grouped, int count)
    {
        var report = Report(grouped);
        int Index(SectionType type) => report.Sections.FindIndex(s => s.Type == type);
        var header = grouped ? SectionType.GroupHeader : SectionType.ReportHeader;
        report.Sections[Index(header)] = new() { Type = header, RepeatGroupHeader = grouped, HeightTwips = 300, NewPageAfter = true, Objects = [Caption("Title")] };
        int details = Index(SectionType.Details);
        report.Sections[details] = new() { Type = SectionType.Details, HeightTwips = 300, Suppress = true, Objects = report.Sections[details].Objects };
        if (grouped) report.Sections[Index(SectionType.GroupFooter)] = new() { Type = SectionType.GroupFooter, Suppress = true };
        report.Sections[Index(SectionType.ReportFooter)] = new() { Type = SectionType.ReportFooter, HeightTwips = 300, NewPageBefore = true, Objects = [Caption("Signoff")] };
        var pages = await Pages(report, count == 1 ? ["Pear"] : []);
        // The report header opens a page. A group header's break belongs to the
        // grouping, which has no next group here. Preserve the existing single title.
        if (grouped) Assert.Equal("Title Signoff", string.Join(" ", pages));
        else Assert.Equal(["Title", "Signoff"], pages);
    }

    private static ReportDocument WithHeaderReader(ReportDocument doc)
    {
        doc = Open(doc.SetScript(new("", "Top", "Crystal", "String", "WhilePrintingRecords; Shared NumberVar n; \"Head\" & ToText(n,0)")));
        return Place(doc, "Page header", "Heading", "@Top", "Formula", 0);
    }

    [Fact]
    public async Task APageHeaderReaderPreservesAllLinesOfAnOverlappingField()
    {
        var doc = WithHeaderReader(Place(Table(), "Details", "Code", "line.code", null, 1800));
        var item = doc.Layout.Sections[Section(doc, "Details")].Objects.Single(o => o.Name == "Item");
        var bytes = doc.SetObjectFormat(new(new("", item.FormatIndex!.Value), [new("CanGrow", "true"), new("KeepTogether", "false")]));
        var lines = Enumerable.Range(1, 90).Select(i => $"Part{i}").ToArray();
        var data = JsonSerializer.SerializeToElement(new { rows = new[] {
            new Dictionary<string, string> { ["line.item"] = string.Join("\r\n", lines), ["line.code"] = "X" } } });
        var print = await PrintedReport.RenderAsync(bytes, data);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var pages = pdf.GetPages().Select(p => p.GetWords().Select(w => w.Text).ToArray()).ToArray();
        Assert.Equal(2, pages.Length);
        Assert.All(pages, page => Assert.Contains("Head0", page));
        Assert.Equal(lines, pages.SelectMany(p => p).Where(w => w.StartsWith("Part", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GrowingOverlappingFieldsKeepTheLastRecordOnPaperWhenSectionKeepTogetherIsOff(bool keepObject)
    {
        var doc = Place(Table(), "Details", "Code", "line.code", null, 1800);
        int details = Section(doc, "Details");
        doc = Open(doc.SetObjectFormat(new(new("", Section: details), [new("KeepSectionTogether", "false")])));
        var item = doc.Layout.Sections[details].Objects.Single(o => o.Name == "Item");
        var bytes = doc.SetObjectFormat(new(new("", item.FormatIndex!.Value),
            [new("CanGrow", "true"), new("KeepTogether", keepObject ? "true" : "false")]));
        var lines = Enumerable.Range(1, 84).Select(i => $"Line{i}").ToArray();
        var data = JsonSerializer.SerializeToElement(new { rows = lines.Chunk(42).Select(chunk =>
            new Dictionary<string, string> { ["line.item"] = string.Join("\r\n", chunk), ["line.code"] = "X" }) });
        var print = await PrintedReport.RenderAsync(bytes, data);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        foreach (var page in pdf.GetPages())
        {
            Assert.Equal(lines.Skip((page.Number - 1) * 42).Take(42), page.GetWords().Select(w => w.Text).Where(w => w != "X"));
            Assert.All(page.Letters, letter => Assert.InRange(letter.StartBaseLine.Y, 0, page.Height));
        }
    }

    [Theory]
    [InlineData("growth")]
    [InlineData("keep")]
    [InlineData("shaded")]
    [InlineData("scoped")]
    [InlineData("plain")]
    [InlineData("unchecked")]
    [InlineData("header")]
    public async Task AnOverlappingGrowingFieldRespectsItsPageSplitRule(string rule)
    {
        var doc = Place(Table(), "Details", "Code", "line.code", null, 1800);
        if (rule == "shaded")
            doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")),
                [new("SectionBackColor", Formula: "If RecordNumber Mod 2 = 0 Then crYellow Else crWhite", Syntax: "Crystal")])));
        if (rule == "scoped")
            doc = Open(doc.InsertControl(new("", Section(doc, "Report header"), "Subreport", "Title", new(0, 0, 4000, 300))
                { ReportName = "Title", Report = Table().SaveDesign(new()) }));
        if (rule == "header") doc = WithHeaderReader(doc);
        var item = doc.Layout.Sections[Section(doc, "Details")].Objects.Single(o => o.Name == "Item");
        var bytes = doc.SetObjectFormat(new(new("", item.FormatIndex!.Value), rule switch
        {
            "growth" => [new("CanGrow", "false", "{line.code} = \"X\"", "Crystal"), new("KeepTogether", "false")],
            "plain" => [new("CanGrow", "true"), new("KeepTogether", "true")],
            "unchecked" or "header" => [new("CanGrow", "true"), new("KeepTogether", "false")],
            _ => [new("CanGrow", "true"), new("KeepTogether", "true", "OnFirstRecord", "Crystal")]
        }));
        var subreports = new Dictionary<string, object>();
        if (rule == "scoped") subreports["/1"] = new[] { new Dictionary<string, string> { ["line.item"] = "Title", ["line.code"] = "Y" } };
        var data = JsonSerializer.SerializeToElement(new { subreports, rows = new[] { "First", "Second" }.Select(name =>
            new Dictionary<string, string> { ["line.item"] = string.Join("\r\n", Enumerable.Range(1, 42).Select(i => name + i)), ["line.code"] = "X" }) });
        var print = await PrintedReport.RenderAsync(bytes, data);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var pages = pdf.GetPages().Select(p => p.GetWords().Select(w => w.Text).ToArray()).ToArray();
        Assert.Equal(2, pages.Length);
        // Without a conditional rule or a header reader the original renderer
        // carries the whole record to the next page in both static cases.
        Assert.Contains("Second1", pages[rule is "plain" or "unchecked" ? 1 : 0]);
        Assert.Contains("Second42", pages[1]);
        if (rule == "scoped") Assert.Contains("Title", pages[0]);
        var lines = pages.SelectMany(p => p).Where(w => w.StartsWith("First", StringComparison.Ordinal) || w.StartsWith("Second", StringComparison.Ordinal)).ToArray();
        Assert.Equal(84, lines.Length);
        Assert.Equal(84, lines.Distinct().Count());
    }

    [Fact]
    public async Task OverlappingParametersStillSplitAfterThePrinterBindsTheirValues()
    {
        var doc = Open(ReportDocument.CreateFromTable("line", [new("id", TableColumnType.Number)]));
        doc = Parameter(Parameter(doc, new() { Name = "Note", Type = "String" }), new() { Name = "Code", Type = "String" });
        doc = Place(Place(doc, "Details", "Word", "?Note", "Parameter", 0), "Details", "Marker", "?Code", "Parameter", 1800);
        var item = doc.Layout.Sections[Section(doc, "Details")].Objects.Single(o => o.Name == "Word");
        var bytes = doc.SetObjectFormat(new(new("", item.FormatIndex!.Value),
            [new("CanGrow", "true"), new("KeepTogether", "true", "OnFirstRecord", "Crystal")]));
        var lines = Enumerable.Range(1, 42).Select(i => $"Part{i}").ToArray();
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { 1, 2 }.Select(id => new Dictionary<string, int> { ["line.id"] = id }),
            parameters = new { Note = string.Join("\r\n", lines), Code = "Z" }
        });
        var print = await PrintedReport.RenderAsync(bytes, data);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var pages = pdf.GetPages().Select(p => p.GetWords().Select(w => w.Text).Where(w => w != "Z").ToArray()).ToArray();
        Assert.Equal(2, pages.Length);
        Assert.True(pages[0].Length > lines.Length);
        Assert.Equal(lines.Concat(lines), pages.SelectMany(p => p));
    }
}
