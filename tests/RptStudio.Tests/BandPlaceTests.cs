using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// The file stores the place of each object. A group header, a group footer and a report footer print it there, whatever
// columns Details has. The expected places are the stored ones: a point is 20 units, and the page starts 18 points in.
public sealed class BandPlaceTests
{
    private const string Header = "Group header 0", Footer = "Group footer 0", End = "Report footer";
    private const double Margin = 18;
    private sealed record Word(string Text, double Left, double Right, double Baseline, bool Bold);

    // Two orders of pears and one of plums. The total of the pears is 75 and of all orders 95.
    private static readonly string Rows = """{"rows":[{"line.item":"Pear","line.quantity":2,"line.amount":30},{"line.item":"Pear","line.quantity":3,"line.amount":45},{"line.item":"Plum","line.quantity":4,"line.amount":20}]}""";

    private static ReportDocument Lines(params (string Field, int Left)[] details)
    {
        var doc = Open(ReportDocument.CreateFromTable("line", [new("item", TableColumnType.Text), new("quantity", TableColumnType.Number), new("amount", TableColumnType.Number)]));
        foreach (var (field, left) in details) doc = Field(doc, "Details", "line." + field, null, left);
        doc = Open(doc.SetScript(new("", "Total", "Crystal", "Number", "Sum({line.amount}, {line.item})")));
        doc = Open(doc.SetScript(new("", "All", "Crystal", "Number", "Sum({line.amount})")));
        return Open(doc.InsertGroup(new("", "line.item", "Ascending")));
    }

    private static ReportDocument Field(ReportDocument doc, string section, string binding, string? kind, int left, int top = 0, int width = 1500) =>
        Open(doc.InsertControl(new("", Section(doc, section), "Field", "Field" + doc.Layout.Sections.Sum(s => s.Objects.Count), new(left, top, width, 240)) { Binding = binding, BindingKind = kind }));

    private static ReportDocument Total(ReportDocument doc, string section, int left, string name = "Total", int top = 0) => Field(doc, section, "@" + name, "Formula", left, top);

    private static ReportDocument Text(ReportDocument doc, string section, string caption, int left, int top = 0, int width = 2200) =>
        Open(doc.InsertControl(new("", Section(doc, section), "Text", "Text" + caption.Replace(" ", ""), new(left, top, width, 240), caption)));

    private static async Task<Word[]> Print(ReportDocument doc, string? rows = null)
    {
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.Deserialize<JsonElement>(rows ?? Rows));
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        return pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => new Word(w.Text, w.Letters[0].StartBaseLine.X, w.Letters[^1].EndBaseLine.X,
            w.Letters[0].StartBaseLine.Y, w.Letters[0].FontName!.Contains("Bold", StringComparison.Ordinal))).ToArray();
    }

    private static void At(double expected, double actual) => Assert.InRange(actual, expected - 0.6, expected + 0.6);
    private static double Edge(int twips) => Margin + twips / 20.0;

    [Theory]
    [InlineData("Details")]
    [InlineData(Header)]
    [InlineData(Footer)]
    public async Task ACaptionKeepsItsFirstLineIndentWithoutRows(string band)
    {
        var doc = Place(Lines(("item", 0)), "Details", "Status-A", "line.quantity", null, 3000);
        doc = Open(doc.InsertControl(new("", Section(doc, band), "Text", "Status_A", new(6000, 0, 2200, 240), "Ready")));
        var caption = TextContentTests.Named(doc, "Status_A");
        doc = Open(doc.SetObjectFormat(new(new("", caption.FormatIndex!.Value), [new("TextLeftIndent", "240"), new("TextFirstIndent", "60"), new("CanGrow", "false")])));
        foreach (var data in new[] { Rows, """{"rows":[]}""" })
        {
            var words = (await Print(doc, data)).Where(word => word.Text == "Ready").ToArray();
            Assert.NotEmpty(words);
            Assert.All(words, word => At(Edge(6300), word.Left));
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(500, true)]
    [InlineData(0, false)]
    public async Task OverlappingDetailFieldsKeepTheirOwnCenters(int left, bool grow)
    {
        var doc = Open(ReportDocument.CreateFromTable("line", [new("item", TableColumnType.Text), new("quantity", TableColumnType.Number)]));
        doc = Field(Field(doc, "Details", "line.item", null, left, width: 2400), "Details", "line.quantity", null, left + 1800);
        var field = doc.Layout.Sections[Section(doc, "Details")].Objects.First();
        doc = Open(doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Alignment", "2"), new("CanGrow", grow ? "true" : "false")])));
        var words = await Print(doc, """{"rows":[{"line.item":"Pear","line.quantity":3}]}""");
        var pear = Assert.Single(words, w => w.Text == "Pear");
        At(Edge(left + 1200), (pear.Left + pear.Right) / 2);
        At(Edge(left + 3300), Assert.Single(words, w => w.Text == "3.00").Right);
    }

    [Fact]
    public async Task OverlappingDetailFieldsInASharedGridKeepTheirOwnCenters()
    {
        var doc = Open(ReportDocument.CreateFromTable("line", [new("item", TableColumnType.Text), new("quantity", TableColumnType.Number)]));
        doc = Field(Field(doc, "Details", "line.item", null, 0, width: 2400), "Details", "line.quantity", null, 1800);
        var field = doc.Layout.Sections[Section(doc, "Details")].Objects.First();
        doc = Open(doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Alignment", "2"), new("CanGrow", "false")])));
        using var input = new MemoryStream(doc.SaveDesign(new()));
        var report = RptParser.Parse(input).Report!;
        report.Sections.Insert(report.Sections.FindIndex(s => s.Type == SectionType.Details),
            new() { Type = SectionType.Details, HeightTwips = 300, Objects = [new TextObject { Name = "Title", Text = "Title", Bounds = new(0, 0, 1200, 240) }] });
        var data = JsonSerializer.Deserialize<JsonElement>("""{"rows":[{"line.item":"Pear","line.quantity":3}]}""");
        var print = await ModelPrinter.RenderAsync(report, PrintData.Read(data, report), new HashSet<string>());
        using var pdf = PdfDocument.Open(print.Pdf);
        var words = Assert.Single(pdf.GetPages()).GetWords().ToArray();
        Assert.Contains(words, w => w.Text == "Title");
        var pear = Assert.Single(words, w => w.Text == "Pear");
        At((report.Page.LeftMarginTwips + 1200) / 20d, (pear.Letters[0].StartBaseLine.X + pear.Letters[^1].EndBaseLine.X) / 2);
    }

    [Fact]
    public async Task ARepeatedColumnKeepsBothPositionsWhenTheFirstCopyCanGrow()
    {
        var doc = Open(ReportDocument.CreateFromTable("line", [new("item", TableColumnType.Text)]));
        doc = Field(Field(doc, "Details", "line.item", null, 5400, width: 1200), "Details", "line.item", null, 6100, width: 1200);
        var field = doc.Layout.Sections[Section(doc, "Details")].Objects.First();
        doc = Open(doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Alignment", "2"), new("CanGrow", "true")])));
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.Deserialize<JsonElement>("""{"rows":[{"line.item":"A0"}]}"""));
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        // Both copies are close enough to be read as a single word.
        var letters = Assert.Single(pdf.GetPages()).Letters.OrderBy(l => l.StartBaseLine.X).ToArray();
        Assert.Equal(["A", "0", "A", "0"], letters.Select(l => l.Value));
        At(Edge(6000), (letters[0].StartBaseLine.X + letters[1].EndBaseLine.X) / 2);
        At(Edge(6100), letters[2].StartBaseLine.X);
    }

    [Theory]
    [InlineData(false, 3, "")]
    [InlineData(false, 6, "")]
    [InlineData(false, 6, "NewPageBefore")]
    [InlineData(true, 3, "")]
    [InlineData(true, 6, "")]
    [InlineData(true, 6, "Subtotal")]
    [InlineData(true, 6, "Hidden")]
    [InlineData(true, 6, "NewPageBefore")]
    [InlineData(true, 6, "NewPageAfter")]
    public async Task AReportFooterThatNeedsAnotherPageLeavesTheLastRecordAndItsGroupBehind(bool repeat, int count, string footer)
    {
        var doc = Open(ReportDocument.CreateFromTable("line", [new("item", TableColumnType.Text)]));
        doc = Field(doc, "Details", "line.item", null, 0);
        if (repeat)
            doc = Text(Open(doc.InsertGroup(new("", "line.item", "Ascending"))), Header, "Heading", 3500);
        doc = Text(doc, End, "Signoff", 0);
        if (footer is "Subtotal" or "Hidden" or "NewPageAfter")
            doc = Text(doc, Footer, "Subtotal", 3500);
        if (footer is "Hidden" or "NewPageAfter" or "NewPageBefore")
        {
            int section = Section(doc, footer == "NewPageBefore" ? End : Footer);
            doc = Open(doc.SetObjectFormat(new(new("", Section: section), [new(footer == "Hidden" ? "SectionSuppress" : footer, "true")])));
        }
        using var input = new MemoryStream(doc.SaveDesign(new()));
        var report = RptParser.Parse(input).Report!;
        report.Sections.Single(s => s.Type == SectionType.Details).HeightTwips = 4000;
        report.Sections.Single(s => s.Type == SectionType.ReportFooter).HeightTwips = 6000;
        if (repeat)
        {
            report.Groups.Single().RepeatGroupHeader = true;
            int index = report.Sections.FindIndex(s => s.Type == SectionType.GroupHeader);
            report.Sections[index] = new() { Type = SectionType.GroupHeader, HeightTwips = 300, RepeatGroupHeader = true, Objects = report.Sections[index].Objects };
        }
        var data = JsonSerializer.SerializeToElement(new { rows = Enumerable.Repeat(new Dictionary<string,string> { ["line.item"] = "Pear" }, count) });
        var print = await ModelPrinter.RenderAsync(report, PrintData.Read(data, report), new HashSet<string>());
        using var pdf = PdfDocument.Open(print.Pdf);
        Assert.Equal(count / 3 + 1, pdf.NumberOfPages);
        Assert.Equal(["Signoff"], pdf.GetPage(pdf.NumberOfPages).GetWords().Select(w => w.Text));
        foreach (var page in pdf.GetPages().SkipLast(1))
        {
            var words = page.GetWords().Select(w => w.Text).ToArray();
            Assert.Equal(repeat, words.Contains("Heading"));
            Assert.Equal(repeat ? 4 : 3, words.Count(w => w == "Pear"));
            Assert.Equal(footer is "Subtotal" or "NewPageAfter" && page.Number == count / 3, words.Contains("Subtotal"));
        }
    }

    [Theory]
    [InlineData(Footer, 0)]
    [InlineData(Footer, 3000)]
    [InlineData(Footer, 6000)]
    [InlineData(Footer, 8500)]
    [InlineData(Header, 3000)]
    [InlineData(Header, 6000)]
    [InlineData(Header, 8500)]
    public async Task ATotalPrintsAtItsPlaceWhateverColumnsDetailsHas(string section, int left)
    {
        // Details with one field, and with a second one that starts between the places.
        foreach (var doc in new[] { Lines(("item", 0)), Lines(("item", 0), ("quantity", 4000)) })
        {
            var totals = (await Print(Total(doc, section, left))).Where(w => w.Text is "75.00" or "20.00").ToArray();
            Assert.Equal(["75.00", "20.00"], totals.Select(w => w.Text));
            Assert.All(totals, w => At(Edge(left + 1500), w.Right));
        }
    }

    [Theory]
    [InlineData(Footer)]
    [InlineData(Header)]
    public async Task ATextAndTheTotalBesideItKeepTheirPlaces(string section)
    {
        var words = await Print(Total(Text(Lines(("item", 0), ("amount", 6000)), section, "Subtotal", 2500), section, 6500));
        Assert.All(words.Where(w => w.Text == "Subtotal"), w => At(Edge(2500), w.Left));
        Assert.Equal(2, words.Count(w => w.Text == "Subtotal"));
        At(Edge(8000), words.Single(w => w.Text == "75.00").Right);
    }

    [Theory]
    [InlineData(Footer)]
    [InlineData(Header)]
    public async Task ATextAloneInAGroupBandPrintsAtItsPlace(string section)
    {
        var words = await Print(Text(Lines(("item", 0), ("amount", 6000)), section, "Subtotal", 3000));
        Assert.Equal(2, words.Count(w => w.Text == "Subtotal"));
        Assert.All(words.Where(w => w.Text == "Subtotal"), w => At(Edge(3000), w.Left));
    }

    [Fact]
    public async Task TheTextsOfAReportFooterPrintOnceEachAtTheirPlacesAndInTheirOwnFormat()
    {
        var doc = Text(Text(Text(Lines(("item", 0), ("amount", 6000)), End, "Prepared", 0), End, "Approved", 5000), End, "Date", 5000, 300);
        var approved = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "TextApproved");
        doc = Open(doc.SetObjectFormat(new(new("", approved.FormatIndex!.Value), [new("FontStyle", "1")])));
        var words = (await Print(doc)).Where(w => w.Text is "Prepared" or "Approved" or "Date").ToDictionary(w => w.Text);
        At(Edge(0), words["Prepared"].Left);
        At(Edge(5000), words["Approved"].Left);
        At(Edge(5000), words["Date"].Left);
        At(15, words["Approved"].Baseline - words["Date"].Baseline);
        Assert.Equal((false, true, false), (words["Prepared"].Bold, words["Approved"].Bold, words["Date"].Bold));
    }

    // The line stands under the records.
    [Fact]
    public async Task ALineAloneInAReportFooterPrintsAtItsPlace()
    {
        var doc = Lines(("item", 0));
        doc = Open(doc.InsertControl(new("", Section(doc, End), "Line", "Rule", new(400, 200, 4000, 0))));
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.Deserialize<JsonElement>(Rows));
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var line = Assert.Single(page.Paths, p => p.IsStroked).GetBoundingRectangle()!.Value;
        At(Edge(400), line.Left);
        At(Edge(4400), line.Right);
        Assert.True(line.Top < page.Letters.Min(l => l.StartBaseLine.Y), "The line is over the records.");
    }

    [Theory]
    [InlineData("Details")]
    [InlineData("Page header")]
    [InlineData(Footer)]
    [InlineData(End)]
    public async Task AFieldPrintsWhenTheNamesOfTableAndColumnAreShortTogether(string section)
    {
        var doc = Open(ReportDocument.CreateFromTable("a", [new("id", TableColumnType.Integer), new("no", TableColumnType.Text)]));
        doc = Open(Field(doc, "Details", "a.id", null, 6000).InsertGroup(new("", "a.id", "Ascending")));
        var words = await Print(Field(doc, section, "a.no", null, 3000), """{"rows":[{"a.id":1,"a.no":"A-1"},{"a.id":2,"a.no":"A-2"}]}""");
        var printed = words.Where(w => w.Text.StartsWith("A-", StringComparison.Ordinal)).ToArray();
        Assert.Equal(section switch { "Page header" => ["A-1"], End => ["A-2"], _ => new[] { "A-1", "A-2" } }, printed.Select(w => w.Text));
        Assert.All(printed, w => At(Edge(3000), w.Left));
    }

    // The pictures of two products, and the same report with a table "p" and a column "i". Also with the logo of the
    // supplier on the same place, and in a section that prints when something in it does and holds nothing else that prints.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task APictureFieldWithShortNamesPrintsAsItDoesWithLongOnes(bool logo, bool alone)
    {
        var doc = Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt")));
        var picture = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Binding == "product.image");
        int band = doc.Layout.Sections.ToList().FindIndex(s => s.Objects.Contains(picture));
        if (logo) doc = Open(doc.InsertControl(new("", band, "Field", "Logo", picture.Bounds) { Binding = "supplier.logo", BindingKind = "Database picture" }));
        if (alone)
        {
            foreach (int other in doc.Layout.Sections[band].Objects.Where(o => o.Name != picture.Name).Select(o => o.FormatIndex!.Value).ToArray())
                doc = Open(doc.SetObjectFormat(new(new("", other), [new("Suppress", "true")])));
            doc = Open(doc.SetObjectFormat(new(new("", Section: band), [new("SuppressBlankSection", "true")])));
        }
        byte[] file = doc.SaveDesign(new());
        string rows = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json"));
        var brief = new RenamedReport(file, name => name switch { "product" => "p", "image" => "i", _ => name });
        Assert.Contains(Open(brief.File).Layout.Sections.SelectMany(s => s.Objects), o => o.Binding == "p.i");
        async Task<SKColor[]> Photos(byte[] report, JsonElement data)
        {
            using var page = SKBitmap.Decode(PrintedReport.ReadPage((await PrintedReport.RenderAsync(report, data)).Pdf, 1).Image);
            return [page.GetPixel((int)(.089 * page.Width), (int)(.253 * page.Width)), page.GetPixel((int)(.089 * page.Width), (int)(.279 * page.Width))];
        }
        var photos = await Photos(brief.File, brief.Data(rows));
        Assert.Equal(await Photos(file, JsonSerializer.Deserialize<JsonElement>(rows)), photos);
        SKColor red = new(213, 31, 69), green = new(7, 154, 115);
        Assert.Equal(logo ? [green, red] : [red, green], photos);
    }

    // "Total-A" and "Total_A" are one name in the print definition, and "_NoRows" ends the names of the copies for a print
    // without records.
    [Theory]
    [InlineData("Total-A", "Total_A", "Total+A")]
    [InlineData("Total_NoRows", "Textbox_9", "Rectangle_3")]
    [InlineData("Total_NoRows", "Total_NoRows_Placed2", "Total NoRows")]
    public async Task TheNamesOfTheObjectsInABandDoNotChangeThePrint(string first, string second, string third)
    {
        async Task<Word[]> Page(string one, string two, string three, string rows)
        {
            var doc = Lines(("item", 0), ("amount", 6000));
            doc = Open(doc.SetScript(new("", "Counter", "Crystal", "Number", "WhilePrintingRecords; Shared NumberVar n; n := n + 1; n")));
            doc = Place(Place(doc, Footer, one, "@Counter", "Formula", 0), Footer, two, "@Counter", "Formula", 6000);
            doc = Open(doc.InsertControl(new("", Section(doc, End), "Text", three, new(0, 0, 2200, 240), "Signoff")));
            doc = Open(doc.InsertControl(new("", Section(doc, End), "Text", two + "End", new(3000, 0, 2200, 240), "Date")));
            doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, Footer)), [new("NewPageAfter", "true")])));
            return await Print(doc, rows);
        }
        foreach (string rows in new[] { Rows, """{"rows":[]}""" })
        {
            var expected = await Page("Left", "Right", "Middle", rows);
            Assert.Contains(expected, w => w.Text == "Signoff");
            Assert.Equal(expected, await Page(first, second, third, rows));
        }
    }

    // The print finds a text with colours, a line through it or an indent by its name. A field there, in Details or in the
    // page header can have almost the same name, and keeps its value.
    [Theory]
    [InlineData(Footer, Footer)]
    [InlineData(Footer, "Details")]
    [InlineData(Footer, "Page header")]
    [InlineData(End, End)]
    [InlineData(End, "Details")]
    public async Task ATextKeepsItsStyleBesideAFieldWithAlmostTheSameName(string band, string other)
    {
        var font = new ReportFont("Arial", 10, false, false, false, false);
        TextContentParagraph colours = new([new("Read", font) { Color = "#000000" }, new("y", font) { Color = "#FF0000" }]),
            struck = new([new("Ready", font with { Strikeout = true }) { Color = "#000000" }]),
            numbered = new([new("Ready ", font) { Color = "#FF0000" }, new("", font) { FieldKind = "Special", Field = "Group Number", Color = "#000000" }]);
        async Task<object[]> Page(string field, string text, TextContentParagraph content, bool indent)
        {
            var doc = Total(Lines(("item", 0), ("amount", 6000)), band, 8000, "All");
            doc = Place(doc, other, field, "line.quantity", null, 3000);
            doc = Open(doc.InsertControl(new("", Section(doc, band), "Text", text, new(500, 0, 2200, 240), "Ready")));
            doc = indent ? Open(doc.SetObjectFormat(new(new("", TextContentTests.Named(doc, text).FormatIndex!.Value), [new("TextLeftIndent", "240"), new("CanGrow", "false")]))) : Open(TextContentTests.Set(doc, text, content));
            var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.Deserialize<JsonElement>(Rows));
            Assert.Empty(print.Warnings);
            using var pdf = PdfDocument.Open(print.Pdf);
            return pdf.GetPages().SelectMany(p => p.Letters.Select(l => (object)(l.Value, l.StartBaseLine, l.Color.ToRGBValues()))
                .Concat(p.Paths.Select(line => (object)line.GetBoundingRectangle()!.Value))).ToArray();
        }
        foreach (var (content, indent) in new[] { (colours, false), (struck, false), (band == Footer ? numbered : colours, false), (struck, true) })
        {
            var expected = await Page("Amount", "Status", content, indent);
            var plain = await Page("Amount", "Status", new([new("Ready", font) { Color = "#000000" }]), false);
            Assert.False(expected.SequenceEqual(plain), "The style does not show.");
            var alike = await Page("Status-A", "Status_A", content, indent);
            Assert.True(expected.SequenceEqual(alike), $"Another print with the style {(indent ? "indent" : content == struck ? "struck" : content == colours ? "colours" : "numbered")}.");
        }
    }

    // The values outside the named group keep their own groups. The last record is in the group North.
    [Fact]
    public async Task ATextInAReportFooterNamesTheLastGroupBesideAFieldWithAlmostTheSameName()
    {
        async Task<string[]> Page(string field, string text)
        {
            var doc = Open(GroupOrderPrintTests.SetOrder(GroupOrderPrintTests.Report(), "Specified",
                GroupOrderPrintTests.Named("Separate", GroupOrderPrintTests.Group("Near", "OneOf", "South; West"))));
            doc = Place(doc, End, field, "ledger.amount", null, 6000);
            doc = Open(doc.InsertControl(new("", Section(doc, End), "Text", text, new(0, 0, 3000, 240), "Last")));
            var font = new ReportFont("Arial", 10, false, false, false, false);
            return await GroupOrderPrintTests.Lines(TextContentTests.Set(doc, text, new TextContentParagraph([new("Last: ", font) { Color = "#000000" },
                new("", font) { FieldKind = "Group name", Field = "Group #1 Name", Color = "#000000" }])));
        }
        var expected = await Page("Amount", "Status");
        Assert.Contains(expected, line => line.StartsWith("North 50.00", StringComparison.Ordinal) || line.Contains("Last: North", StringComparison.Ordinal));
        Assert.Equal(expected, await Page("Status-A", "Status_A"));
    }

    // Without an object in Details the report has no table of records.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheTextOfAReportFooterStandsUnderTheReportHeaderWhenDetailsIsEmpty(bool grouped)
    {
        var doc = Open(ReportDocument.CreateFromTable("line", [new("item", TableColumnType.Text), new("quantity", TableColumnType.Number), new("amount", TableColumnType.Number)]));
        if (grouped) doc = Open(doc.InsertGroup(new("", "line.item", "Ascending")));
        var words = await Print(Text(Text(doc, "Report header", "Heading", 0), End, "Signoff", 0));
        Assert.True(words.Single(w => w.Text == "Heading").Baseline - words.Single(w => w.Text == "Signoff").Baseline > doc.Layout.Sections[Section(doc, "Report header")].HeightTwips / 20d - 1);
    }

    // A suppressed formula that counts at print time is the only object of a group header. The caption of a subreport that
    // opens on demand keeps its link.
    [Theory]
    [InlineData("Details", 3)]
    [InlineData(Footer, 2)]
    [InlineData(End, 1)]
    public async Task ASuppressedFormulaInABandLeavesTheLinksOfLaterSubreports(string section, int links)
    {
        var doc = Lines(("item", 0));
        doc = Open(doc.SetScript(new("", "Counter", "Crystal", "Number", "WhilePrintingRecords; Shared NumberVar n; n := n + 1; n")));
        doc = Place(doc, Header, "Hidden", "@Counter", "Formula", 0);
        doc = Open(doc.SetObjectFormat(new(new("", Named(doc, "Hidden")), [new("Suppress", "true")])));
        doc = Open(doc.InsertControl(new("", Section(doc, section), "Subreport", "More", new(5000, 0, 3000, 300)) { Report = ReportDocument.CreateBlank(), ReportName = "More.rpt" }));
        doc = Open(doc.SetObjectFormat(new(new("", Named(doc, "More")), [new("OnDemand", "true")])));
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.Deserialize<JsonElement>(Rows));
        Assert.Equal(links, print.Links.Count);

        static int Named(ReportDocument doc, string name) => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value;
    }

    // Two groups fit on one page. A footer that never prints does not end it, also when it is set to print at the bottom.
    [Fact]
    public async Task ASuppressedGroupFooterAtTheBottomOfThePageDoesNotEndThePage()
    {
        var doc = Text(Lines(("item", 0)), Footer, "Hidden", 0);
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, Footer)), [new("SectionSuppress", "true"), new("PrintAtBottom", "true")])));
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.Deserialize<JsonElement>(Rows));
        using var pdf = PdfDocument.Open(print.Pdf);
        Assert.Equal(["Pear", "Pear", "Pear", "Plum", "Plum"], Assert.Single(pdf.GetPages()).GetWords().Select(w => w.Text));
    }

    // The main report, and a subreport above a text of the parent. The empty footer has 30 pt. The frame of the subreport
    // can cut the objects of the other footer off.
    [Theory]
    [InlineData(false, false, 0, "Mark", 30)]
    [InlineData(false, true, 0, "Mark", 0)]
    [InlineData(true, false, 0, "Mark", 30)]
    [InlineData(true, true, 0, "Mark", 0)]
    [InlineData(true, false, 9000, "Mark", 30)]
    [InlineData(true, false, 9500, "Mark", 30)]
    [InlineData(true, false, 0, "RptStudioBand", 30)]
    public async Task AnEmptyReportFooterAboveAnotherKeepsItsHeightUnlessItSuppressesABlankSection(bool child, bool suppressBlank, int left, string name, double height)
    {
        // With all objects of the subreport outside the frame, too.
        var doc = Total(Text(Lines(("item", left > 9000 ? left : 0)), End, "Signoff", left), End, left + 1000, "All");
        string rows = Rows;
        if (child)
        {
            var parent = Open(ReportDocument.CreateFromTable("parent", [new("id", TableColumnType.Integer)]));
            parent = Open(parent.InsertControl(new("", Section(parent, "Details"), "Subreport", "Lines", new(0, 0, 9000, 300)) { Report = doc.SaveDesign(new()), ReportName = "Lines.rpt" }));
            doc = Text(parent, End, "After", 0);
            rows = "{\"rows\":[{\"parent.id\":1}],\"subreports\":{\"Lines\":" + JsonNode.Parse(Rows)!["rows"]!.ToJsonString() + "}}";
        }
        byte[] file = doc.SaveDesign(new());
        async Task<(double Signoff, double After)> Baselines(bool withEmpty)
        {
            using var input = new MemoryStream(file);
            var report = RptParser.Parse(input).Report!;
            var part = child ? report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Single().Report! : report;
            // An object can have a name like those of the print.
            for (int i = 0; i < 9; i++) part.Sections.First(s => s.Type == SectionType.Details).Objects.Add(new TextObject { Name = name + i, Text = "Mark", Bounds = new(5000, 0, 900, 240) });
            if (withEmpty) part.Sections.Insert(part.Sections.FindIndex(s => s.Type == SectionType.ReportFooter),
                new() { Type = SectionType.ReportFooter, HeightTwips = 600, SuppressBlank = suppressBlank });
            var print = await ModelPrinter.RenderAsync(report, PrintData.Read(JsonSerializer.Deserialize<JsonElement>(rows), report), new HashSet<string>());
            using var pdf = PdfDocument.Open(print.Pdf);
            var words = Assert.Single(pdf.GetPages()).GetWords().ToLookup(w => w.Text, w => w.Letters[0].StartBaseLine.Y);
            Assert.Equal(left == 0, words.Contains("Signoff"));
            return (words["Signoff"].FirstOrDefault(), child ? words["After"].Single() : 0);
        }
        var without = await Baselines(false);
        var with = await Baselines(true);
        if (left == 0) At(height, without.Signoff - with.Signoff);
        if (child) At(height, without.After - with.After);
    }

    // The print leaves out a grid without a column field and a picture that cannot be read. The band keeps its height, and
    // the rest of the report prints.
    [Theory]
    [InlineData(Header, true)]
    [InlineData(Footer, true)]
    [InlineData(End, true)]
    [InlineData(Header, false)]
    [InlineData(Footer, false)]
    [InlineData(End, false)]
    public async Task ABandWhoseOnlyObjectCannotPrintKeepsItsHeight(string section, bool grid)
    {
        var doc = Text(Total(Lines(("item", 0)), "Page footer", 0, "All"), section, "Blank", 1000);
        async Task<string[]> Page(ReportObject? other)
        {
            using var input = new MemoryStream(doc.SaveDesign(new()));
            var report = RptParser.Parse(input).Report!;
            var band = report.Sections.Single(s => s.Objects.OfType<TextObject>().Any(t => t.Text == "Blank"));
            var blank = band.Objects.OfType<TextObject>().Single(t => t.Text == "Blank");
            if (other != null)
            {
                Assert.True(band.Objects.Remove(blank));
                other.Bounds = blank.Bounds;
                band.Objects.Add(other);
            }
            var print = await ModelPrinter.RenderAsync(report, PrintData.Read(JsonSerializer.Deserialize<JsonElement>(Rows), report), new HashSet<string>());
            using var pdf = PdfDocument.Open(print.Pdf);
            return Assert.Single(pdf.GetPages()).GetWords().Where(w => w.Text != "Blank")
                .Select(w => FormattableString.Invariant($"{w.Text} {w.Letters[0].StartBaseLine.X:0.0} {w.Letters[0].StartBaseLine.Y:0.0}")).ToArray();
        }
        var expected = await Page(null);
        Assert.Contains(expected, w => w.StartsWith("Plum", StringComparison.Ordinal));
        Assert.Equal(expected, await Page(grid
            ? new CrossTabObject { RowGroupFields = { "item" }, Cells = { new CrossTabCell("amount", AggregateFunction.Sum) } }
            : new ImageObject { Source = ImageSourceKind.Embedded }));
    }

    // The frame of the subreport cuts off the text beside such a grid, so nothing in the footer prints.
    [Fact]
    public async Task ASubreportThatCutsOffTheRestOfABandWithSuchAGridPrintsItsRecords()
    {
        var parent = Open(ReportDocument.CreateFromTable("parent", [new("id", TableColumnType.Integer)]));
        byte[] child = Text(Lines(("item", 0)), End, "Far", 4000).SaveDesign(new());
        using var input = new MemoryStream(parent.InsertControl(new("", Section(parent, "Details"), "Subreport", "Lines", new(0, 0, 3000, 300)) { Report = child, ReportName = "Lines.rpt" }));
        var report = RptParser.Parse(input).Report!;
        report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Single().Report!.Sections.Single(s => s.Type == SectionType.ReportFooter && s.Objects.Count > 0).Objects
            .Add(new CrossTabObject { Name = "Grid", Bounds = new(0, 0, 2000, 240), RowGroupFields = { "item" }, Cells = { new CrossTabCell("amount", AggregateFunction.Sum) } });
        string rows = "{\"rows\":[{\"parent.id\":1}],\"subreports\":{\"Lines\":" + JsonNode.Parse(Rows)!["rows"]!.ToJsonString() + "}}";
        using var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(report, PrintData.Read(JsonSerializer.Deserialize<JsonElement>(rows), report), new HashSet<string>())).Pdf);
        Assert.Equal(["Pear", "Pear", "Pear", "Plum", "Plum"], Assert.Single(pdf.GetPages()).GetWords().Select(w => w.Text));
    }

    // An empty Details row takes its height too: 30 pt of page header, 111.95 of report header, two groups of 12.5 + 11 + 12.5
    // and 25 above the grid.
    [Fact]
    public async Task ACrossTabInAReportFooterPrintsBelowTheRecords()
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAgingReportFooter.rpt"));
        var rows = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AgingInvoices.json")));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(file, rows)).Pdf);
        var page = Assert.Single(pdf.GetPages());
        double top = page.Paths.Where(p => p.IsStroked && p.GetBoundingRectangle() is { Width: > 50 }).Min(p => page.Height - p.GetBoundingRectangle()!.Value.Top);
        Assert.InRange(top, Margin + 30 + 111.95 + 72 + 25 - 1.5, Margin + 30 + 111.95 + 72 + 25 + 1.5);
    }
}
