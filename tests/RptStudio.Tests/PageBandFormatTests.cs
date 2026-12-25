using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;
using static RptStudio.Tests.CrewReport;
using Model = Majorsilence.Crystal.Model;

namespace RptStudio.Tests;

// A page footer without a database field is a band of the page and has no record. The results of its format formulas are in the
// records, and each page takes those of its last record, as a footer with a field does (see PageFooterRecordTests).
public sealed class PageBandFormatTests
{
    private const string Red = "If {Crew.Units} > 30 Then crRed Else crBlue";

    public static TheoryData<string, string, string> Values()
    {
        var cases = new TheoryData<string, string, string>();
        foreach (string band in new[] { "Report header", "Page header", "Details", "Report footer", "Page footer" })
        {
            cases.Add(band, "@Fixed", "<12>");
            cases.Add(band, "Print Date", "<2025-10-31>");
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Values))]
    public async Task ADisplayStringPrintsInEveryBand(string band, string source, string expected)
    {
        string text = source == "@Fixed" ? "ToText(CurrentFieldValue, 0)" : "ToText(CurrentFieldValue, \"yyyy-MM-dd\")";
        var report = Format(Mark(band, source), new PropertyEdit("DisplayString", Formula: $"\"<\" + {text} + \">\"", Syntax: "Crystal"));
        var (pages, warnings) = await Print(report, 40);
        Assert.Empty(warnings);
        Assert.Equal(2, pages.Count);
        Assert.Equal(band switch { "Details" => 40, "Page header" or "Page footer" => 2, _ => 1 }, pages.Sum(p => p.Words.Count(w => w.Text == expected)));
        Assert.DoesNotContain(pages.SelectMany(p => p.Words), w => w.Text.Contains("not", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    // The result is the same for every record, and still reads one.
    [InlineData(false, true)]
    public async Task AFormatThatReadsARecordFollowsTheLastRecordOfThePage(bool grouped, bool uniform)
    {
        var report = Mark("Page footer", "@Fixed");
        if (grouped) report = Open(report.InsertGroup(new("", "Crew.Name", "Ascending")));
        report = Format(report, new PropertyEdit("FontColor", Formula: uniform ? "If {Crew.Units} > 0 Then crRed Else crBlue" : Red, Syntax: "Crystal"),
            new("DisplayString", Formula: uniform ? "\"<all>\"" : "\"<\" + ToText({Crew.Units}, 0) + \">\"", Syntax: "Crystal"),
            new("TopLine", Formula: uniform ? "crNoLine" : "If {Crew.Units} > 30 Then crSingleLine Else crNoLine", Syntax: "Crystal"),
            new("HyperlinkType", "0"), new("Hyperlink", Formula: "\"https://example.invalid/\" & " + (uniform ? "\"all\"" : "ToText({Crew.Units}, 0)"), Syntax: "Crystal"));
        var (pages, warnings) = await Print(report, 70);
        Assert.Empty(warnings);
        Assert.True(pages.Count >= 3);
        Assert.Contains(pages, p => p.Last <= 30);
        foreach (var page in pages)
        {
            var mark = Assert.Single(page.Words, w => w.Text.StartsWith('<'));
            Assert.Equal(uniform ? "<all>" : FormattableString.Invariant($"<{page.Last}>"), mark.Text);
            Assert.Equal(uniform || page.Last > 30 ? (1, 0, 0) : (0, 0, 1), Colour(mark));
            Assert.Equal(!uniform && page.Last > 30 ? 1 : 0, page.Strokes.Count(s => s.Width > 90));
            Assert.Equal("https://example.invalid/" + (uniform ? "all" : page.Last.ToString(CultureInfo.InvariantCulture)), Assert.Single(page.Links));
        }
    }

    [Theory]
    [InlineData("RecordNumber > 30")]
    [InlineData("Previous({Crew.Units}) > 29")]
    public async Task APrintTimeRuleReadsTheLastRecordOfThePage(string rule)
    {
        var report = Format(Mark("Page footer", "Print Date"), new PropertyEdit("FontColor", Formula: $"If {rule} Then crRed Else crBlue", Syntax: "Crystal"));
        var (pages, warnings) = await Print(report, 70);
        Assert.Empty(warnings);
        foreach (var page in pages)
            Assert.Equal(page.Last > 30 ? (1, 0, 0) : (0, 0, 1), Colour(page.Words.MinBy(w => w.BoundingBox.Bottom)!));
    }

    [Theory]
    [InlineData("#FFFF00", null)]
    [InlineData(null, "crYellow")]
    [InlineData(null, "If {Crew.Units} > 30 Then crYellow Else crSilver")]
    public async Task ThePageFooterHasItsSectionColour(string? colour, string? formula)
    {
        var report = Open(Mark("Page footer", "@Fixed").InsertControl(new("", Section(Plain.Value, "Page footer"), "Line", "Rule", new(3000, 100, 2400, 0))));
        report = Open(report.SetObjectFormat(new(new("", Section: Section(report, "Page footer")), [formula == null ? new("SectionBackColor", colour) : new("SectionBackColor", Formula: formula, Syntax: "Crystal")])));
        var (pages, warnings) = await Print(report, 70);
        Assert.Empty(warnings);
        foreach (var page in pages)
        {
            var fill = Assert.Single(page.Fills);
            Assert.Equal(formula?.Contains("Silver", StringComparison.Ordinal) == true && page.Last <= 30 ? .75 : 1, Math.Round(fill.Red, 2));
            // From margin to margin, and under the line.
            Assert.True(fill.Width > 500, $"{fill.Width}");
            Assert.True(fill.Order < Assert.Single(page.Strokes).Order);
        }
    }

    // The converter hides each item of the band, and the band itself keeps its height.
    [Theory]
    [InlineData("PageNumber = 2", "#FFFF00")]
    [InlineData("PageNumber = 2", null)]
    [InlineData("PageNumber <> TotalPageCount", "#FFFF00")]
    [InlineData("1 = 1", "#FFFF00")]
    public async Task ASuppressedPageFooterHasNoColour(string rule, string? colour)
    {
        var report = Mark("Page footer", "@Fixed");
        report = Open(report.SetObjectFormat(new(new("", Section: Section(report, "Page footer")), [new("SectionSuppress", Formula: rule, Syntax: "Crystal"),
            colour != null ? new("SectionBackColor", colour) : new("SectionBackColor", Formula: "If {Crew.Units} > 30 Then crYellow Else crSilver", Syntax: "Crystal")])));
        var (pages, warnings) = await Print(report, 70);
        Assert.Empty(warnings);
        Assert.Equal(3, pages.Count);
        for (int number = 1; number <= 3; number++)
        {
            bool hidden = rule switch { "PageNumber = 2" => number == 2, "1 = 1" => true, _ => number != 3 };
            Assert.Equal(hidden ? 0 : 1, pages[number - 1].Words.Count(w => w.Text.StartsWith("12", StringComparison.Ordinal)));
            Assert.Equal(hidden ? 0 : 1, pages[number - 1].Fills.Count);
        }
    }

    [Fact]
    public async Task AFormulaWithoutARecordKeepsItsFormatWhenNothingIsSelected()
    {
        var report = Format(Select(Mark("Page footer", "@Fixed"), "{Crew.Units} > 1000"), new PropertyEdit("FontColor", Formula: "If 1 = 1 Then crRed Else crBlue", Syntax: "Crystal"),
            new("DisplayString", Formula: "\"fixed\"", Syntax: "Crystal"));
        var (pages, warnings) = await Print(report, 5);
        Assert.Empty(warnings);
        Assert.Equal((1, 0, 0), Colour(Assert.Single(Assert.Single(pages).Words, w => w.Text == "fixed")));
        // One that reads a record has none to read.
        report = Format(Select(Mark("Page footer", "@Fixed"), "{Crew.Units} > 1000"), new PropertyEdit("FontColor", Formula: "If {Crew.Units} > 0 Then crRed Else crBlue", Syntax: "Crystal"));
        Assert.Equal((0, 0, 0), Colour(Assert.Single(Assert.Single((await Print(report, 5)).Pages).Words)));
    }

    // The converter puts a footer with a field into the table, and only the other one is the page's own band.
    [Theory]
    [InlineData("PageNumber = 1", null, false)]
    [InlineData(null, "PageNumber = 2", true)]
    [InlineData("PageNumber = 1", "PageNumber = 2", true)]
    public void ABandHasTheSuppressionOfItsOwnSection(string? ofTheTable, string? ofTheBand, bool hidden)
    {
        static Model.Section Footer(string? rule, Model.Objects.ReportObject item) => new() { Type = Model.SectionType.PageFooter, HeightTwips = 300, BackColor = "#FFFF00", SuppressFormula = rule, Objects = [item] };
        static Model.Objects.FieldObject Field(string name) => new() { Name = name, FieldName = "Crew.Units", Bounds = new(0, 0, 2000, 240), Format = new() };
        var report = new Model.ReportDefinition
        {
            Sections = [new() { Type = Model.SectionType.Details, HeightTwips = 300, Objects = [Field("Units")] }, Footer(ofTheTable, Field("Last")),
                Footer(ofTheBand, new Model.Objects.TextObject { Name = "Foot", Text = "Foot", Bounds = new(0, 0, 2000, 240), Format = new() })]
        };
        report.Fields.Add(new Model.Fields.DatabaseField { Name = "Crew.Units", TableName = "Crew", ColumnName = "Units" });
        string rdl = PrintPageFooter.PaintBands(report, () => (new Majorsilence.Crystal.Converter.RdlConverter().Convert(report), [])).Main;
        var band = Assert.Single(XDocument.Parse(rdl).Descendants(), e => e.Name.LocalName == "PageFooter");
        Assert.Contains("Foot", band.Value, StringComparison.Ordinal);
        var box = Assert.Single(band.Descendants(), e => e.Name.LocalName == "Rectangle");
        Assert.Equal("#FFFF00", Assert.Single(box.Descendants(), e => e.Name.LocalName == "BackgroundColor").Value);
        string? rule = box.Descendants().SingleOrDefault(e => e.Name.LocalName == "Hidden")?.Value;
        if (hidden) Assert.Matches(@"PageNumber.*2", rule);
        else Assert.Null(rule);
        Assert.DoesNotContain('\uE0F7', rdl);
        Assert.All(report.Sections.Skip(1), s => Assert.Equal("#FFFF00", s.BackColor));
    }

    // A formula with the name of the column takes the name in the RDL. The color goes with the text all the same.
    [Fact]
    public async Task TheColourReadsTheFieldThatTheTextReads()
    {
        var report = Open(Mark("Page footer", "@Fixed").SetScript(new("", "Units", "Crystal", "Number", "1")));
        report = Open(report.SetObjectFormat(new(new("", Section: Section(report, "Page footer")),
            [new("SectionSuppress", Formula: "PageNumber > 0 And {Crew.Units} > 30", Syntax: "Crystal"), new("SectionBackColor", "#FFFF00")])));
        var (pages, _) = await Print(report, 70);
        var texts = pages.Select(p => p.Words.Count(w => w.Text.StartsWith("12", StringComparison.Ordinal))).ToArray();
        Assert.Equal(texts, pages.Select(p => p.Fills.Count));
        Assert.Contains(0, texts);
    }

    // One result that is no such format leaves only its own format out. When the group selection leaves no group, the page
    // has no record: a comparison then has no result, and nothing to warn about.
    [Theory]
    [InlineData("Suppress", "{Crew.Units} > 30", true)]
    [InlineData("FontSize", "PageNumber + 500", false)]
    public async Task AResultThatIsNoFormatCostsOnlyItsOwnFormat(string property, string rule, bool empty)
    {
        // The text reads the page number, so all its formats wait for the page.
        var report = Place(Open(Plain.Value.SetScript(new("", "Page", "Crystal", "String", "\"12\" + ToText(PageNumber, 0)"))), "Page footer", "Mark", "@Page", "Formula", 3000);
        if (empty) report = Select(Open(report.InsertGroup(new("", "Crew.Name", "Ascending"))), "Sum({Crew.Units}, {Crew.Name}) > 100000", "Group selection");
        report = Format(report, new PropertyEdit(property, Formula: rule, Syntax: "Crystal"), new("FontColor", Formula: "If PageNumber = 1 Then crRed Else crBlue", Syntax: "Crystal"));
        var (pages, warnings) = await Print(report, 5);
        if (empty) Assert.Empty(warnings);
        else Assert.Contains(property, Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Equal((1, 0, 0), Colour(Assert.Single(Assert.Single(pages).Words, w => w.Text.StartsWith("12", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task CanGrowByRecordPrintsTheTextOnceAndSaysWhoseSettingItIs()
    {
        var report = Format(Mark("Page footer", "@Fixed"), new PropertyEdit("CanGrow", Formula: "{Crew.Units} > 30", Syntax: "Crystal"));
        var (pages, warnings) = await Print(report, 70);
        Assert.Equal("Mark: a page header or footer without a field has no record, so the format is that of the first record.", Assert.Single(warnings));
        // Printed twice in one place, the number reads 1122.
        foreach (var page in pages) Assert.StartsWith("12", page.Words.MinBy(w => w.BoundingBox.Bottom)!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APictureHasTheFrameOfTheLastRecord()
    {
        var report = Open(Plain.Value.InsertControl(new("", Section(Plain.Value, "Page footer"), "Picture", "Mark", new(3000, 0, 0, 0)) { Image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PictureMark.png")) }));
        report = Format(report, new PropertyEdit("BackColor", Formula: "If {Crew.Units} > 30 Then crYellow Else crSilver", Syntax: "Crystal"));
        var (pages, warnings) = await Print(report, 70);
        Assert.Empty(warnings);
        foreach (var page in pages) Assert.Equal(page.Last <= 30 ? .75 : 1, Math.Round(Assert.Single(page.Fills).Red, 2));
    }

    // Without parameters, which a report would have to answer.
    private static readonly Lazy<ReportDocument> Plain = new(() => Place(Open(ReportDocument.CreateFromTable("Crew",
        [new("Name", TableColumnType.Text), new("Key", TableColumnType.Text), new("Units", TableColumnType.Number)])), "Details", "KeyField", "Crew.Key", null, 9000));

    private sealed record Fill(double Red, double Width, int Order);
    private sealed record Stroke(double Width, int Order);
    private sealed record PrintedPage(int Last, IReadOnlyList<Word> Words, IReadOnlyList<Fill> Fills, IReadOnlyList<Stroke> Strokes, IReadOnlyList<string> Links);

    private static ReportDocument Mark(string band, string source)
    {
        var doc = Open(Plain.Value.SetScript(new("", "Fixed", "Crystal", "Number", "12")));
        return Place(doc, band, "Mark", source, source[0] == '@' ? "Formula" : "Special", 3000);
    }

    private static ReportDocument Format(ReportDocument doc, params PropertyEdit[] edits) =>
        Open(doc.SetObjectFormat(new(new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Mark").FormatIndex!.Value), edits)));

    private static async Task<(List<PrintedPage> Pages, IReadOnlyList<string> Warnings)> Print(ReportDocument doc, int count)
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            reportDate = "2025-10-31",
            rows = Enumerable.Range(1, count).Select(i => new Dictionary<string, object?> { ["Crew.Name"] = i <= 40 ? "A" : "B", ["Crew.Key"] = "K" + i.ToString(CultureInfo.InvariantCulture), ["Crew.Units"] = i })
        });
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), data);
        using var pdf = PdfDocument.Open(print.Pdf);
        return ([.. pdf.GetPages().Select(page =>
        {
            var words = page.GetWords().ToArray();
            // The page itself is a clip of its full size.
            var paths = page.Paths.Select((p, order) => (Path: p, Box: p.GetBoundingRectangle()!.Value, Order: order)).Where(p => p.Path.IsFilled || p.Path.IsStroked).ToArray();
            return new PrintedPage(words.Where(w => w.Text is ['K', ..]).Select(w => int.Parse(w.Text.AsSpan(1), CultureInfo.InvariantCulture)).DefaultIfEmpty().Max(), words,
                [.. paths.Where(p => p.Path.IsFilled).Select(p => new Fill(p.Path.FillColor!.ToRGBValues().r, p.Box.Width, p.Order))],
                [.. paths.Where(p => p.Path.IsStroked).Select(p => new Stroke(p.Box.Width, p.Order))], [.. page.GetHyperlinks().Select(l => l.Uri)]);
        })], print.Warnings);
    }

    private static (double, double, double) Colour(Word word) => word.Letters[0].Color.ToRGBValues();
}
