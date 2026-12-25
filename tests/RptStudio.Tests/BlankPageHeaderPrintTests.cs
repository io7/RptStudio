using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class BlankPageHeaderPrintTests
{
    [Theory]
    [InlineData(0, null)]
    [InlineData(1200, null)]
    [InlineData(0, "SuppressBlankSection")]
    [InlineData(0, "Underlay")]
    [InlineData(0, "PaintedUnderlay")]
    public async Task EmptyHeaderUsesItsStoredHeightOnEachPage(int spacerTop, string? setting)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        int header = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page header");
        int detail = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        if (spacerTop > 0)
            doc = ReportDocument.Open(doc.InsertControl(new("", header, "Text", "Spacer", new(0, spacerTop, 100, 200), "Spacer")));
        while (doc.Layout.Sections[header].Objects.LastOrDefault() is { } item)
            doc = ReportDocument.Open(doc.DeleteControl(item.Id));
        if (setting == "PaintedUnderlay")
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: header),
                [new("Underlay", "true"), new("SectionBackColor", "#EFFAF0")])));
        else if (setting != null)
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: header), [new(setting, "true")])));
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: detail),
            [new("NewPageAfter", Formula: "Not OnLastRecord", Syntax: "Crystal")])));
        var input = JsonSerializer.SerializeToElement(new { rows = new[] { "A", "B", "C" }
            .Select(id => new Dictionary<string, object> { ["customer.name"] = "Line" + id }) });
        using var normal = await Print(doc.SaveDesign(new()));
        using var hidden = await Print(doc.SetObjectFormat(new(new("", Section: header), [new("SectionSuppress", "true")])));
        Assert.Equal(3, normal.NumberOfPages);
        Assert.Equal(normal.NumberOfPages, hidden.NumberOfPages);
        double height = setting is "Underlay" or "PaintedUnderlay" ? 0 : doc.Layout.Sections[header].HeightTwips / 20d;
        foreach (var page in normal.GetPages())
        {
            string text = "Line" + (char)('A' + page.Number - 1);
            double baseline = page.GetWords().Single(w => w.Text == text).Letters[0].StartBaseLine.Y;
            double reference = hidden.GetPage(page.Number).GetWords().Single(w => w.Text == text).Letters[0].StartBaseLine.Y;
            Assert.Equal(height, reference - baseline, 2);
        }

        async Task<PdfDocument> Print(byte[] bytes)
        {
            var result = await PrintedReport.RenderAsync(bytes, input);
            Assert.Empty(result.Warnings);
            return PdfDocument.Open(result.Pdf);
        }
    }

    [Fact]
    public async Task AnEmptyHeaderPaintsItsUnderlayBehindTheFirstRowOnEachPage()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        int Section(string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        int header = Section("Page header");
        while (doc.Layout.Sections[header].Objects.LastOrDefault() is { } item)
            doc = ReportDocument.Open(doc.DeleteControl(item.Id));
        doc = ReportDocument.Open(doc.InsertControl(new("", Section("Report header"), "Text", "Title", new(0, 0, 1800, 220), "Title")));
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: header),
            [new("Underlay", "true"), new("SectionBackColor", "#EFFAF0")])));
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: Section("Details")),
            [new("NewPageAfter", Formula: "Not OnLastRecord", Syntax: "Crystal")])));
        var input = JsonSerializer.SerializeToElement(new { rows = new[] { "A", "B", "C" }
            .Select(id => new Dictionary<string, object> { ["customer.name"] = "Line" + id }) });
        var result = await PrintedReport.RenderAsync(doc.SaveDesign(new()), input);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        foreach (var page in pdf.GetPages())
        {
            var fill = Assert.Single(page.Paths, p => p.IsFilled && p.FillColor?.ToRGBValues() is { } c &&
                Math.Abs(c.r * 255 - 239) < 1 && Math.Abs(c.g * 255 - 250) < 1 && Math.Abs(c.b * 255 - 240) < 1);
            var bounds = fill.GetBoundingRectangle()!.Value;
            Assert.Equal(36, bounds.Left, .1);
            Assert.Equal(558.95, bounds.Right, .1);
            Assert.Equal(page.Number == 1 ? 65.1 : 35.1, page.Height - bounds.Top, .1);
            Assert.Equal(17, bounds.Height, .1);
            var name = page.GetWords().Single(w => w.Text == "Line" + (char)('A' + page.Number - 1));
            Assert.InRange(name.BoundingBox.Bottom, bounds.Bottom, bounds.Top);

            // Geometry alone cannot distinguish a background from a rectangle
            // drawn over the text.
            using var raster = SKBitmap.Decode(PrintedReport.ReadPage(result.Pdf, page.Number).Image);
            double scale = raster.Height / page.Height;
            var word = name.BoundingBox;
            int ink = 0, green = 0;
            for (int y = (int)((page.Height - word.Top) * scale); y < (page.Height - word.Bottom) * scale; y++)
                for (int x = (int)(word.Left * scale); x < word.Right * scale; x++)
                {
                    var pixel = raster.GetPixel(x, y);
                    if (pixel.Red < 96 && pixel.Green < 96 && pixel.Blue < 96) ink++;
                    if (pixel.Red == 239 && pixel.Green == 250 && pixel.Blue == 240) green++;
                }
            Assert.True(ink > 8 && green > 8, $"Expected visible {name.Text} on green paper.");
        }
    }

    [Fact]
    public async Task AnEmptyPageHeaderPreservesTheExistingBlankPagesWithNoRecords()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ScriptRunningTotal.rpt"));
        var data = JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>(),
            parameters = new { Customer = 1, StatementDate = "2025-10-31", ReportingCurrency = 12.34 } });
        var result = await PrintedReport.RenderAsync(source, data);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        Assert.All(pdf.GetPages(), page => Assert.Empty(page.GetWords()));
    }

    // The first steps in a new report. On its only page the text of the page header stands under the report header.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATextInThePageHeaderOfANewReportPrintsOnce(bool title)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateBlank());
        int Section(string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        if (title) doc = ReportDocument.Open(doc.InsertControl(new("", Section("Report header"), "Text", "Title", new(0, 0, 3000, 240), "Title")));
        doc = ReportDocument.Open(doc.InsertControl(new("", Section("Page header"), "Text", "Heading", new(0, 0, 3000, 240), "Heading")));
        doc = ReportDocument.Open(doc.InsertControl(new("", Section("Details"), "Text", "Line", new(0, 0, 3000, 240), "Line")));
        var printed = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { }));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var words = Assert.Single(pdf.GetPages()).GetWords().ToDictionary(w => w.Text, w => w.Letters[0].StartBaseLine.Y);
        Assert.Equal(title ? 3 : 2, words.Count);
        Assert.Equal(doc.Layout.Sections[Section("Page header")].HeightTwips / 20d, words["Heading"] - words["Line"], 2);
        if (title) Assert.Equal(doc.Layout.Sections[Section("Report header")].HeightTwips / 20d, words["Title"] - words["Heading"], 2);
    }

    // Each group of the subreport ends its page and starts the page numbers again.
    [Fact]
    public async Task ThePageHeaderPrintsOnEachPageWhenASubreportStartsThePageNumbersAgain()
    {
        static int Section(ReportDocument doc, string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        var child = ReportDocument.Open(ReportDocument.CreateFromTable("line", [new("item", TableColumnType.Text)]));
        child = ReportDocument.Open(child.InsertControl(new("", Section(child, "Details"), "Field", "Item", new(0, 0, 1500, 240)) { Binding = "line.item" }));
        child = ReportDocument.Open(child.InsertGroup(new("", "line.item", "Ascending")));
        int footer = Section(child, "Group footer 0");
        child = ReportDocument.Open(child.InsertControl(new("", footer, "Text", "End", new(0, 0, 1500, 240), "End")));
        child = ReportDocument.Open(child.SetObjectFormat(new(new("", Section: footer), [new("NewPageAfter", "true"), new("ResetPageNumberAfter", "true")])));
        var doc = ReportDocument.Open(ReportDocument.CreateBlank());
        doc = ReportDocument.Open(doc.InsertControl(new("", Section(doc, "Page header"), "Text", "Heading", new(0, 0, 3000, 240), "Heading")));
        doc = ReportDocument.Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Lines", new(0, 0, 9000, 300)) { Report = child.SaveDesign(new()), ReportName = "Lines.rpt" }));
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").FormatIndex!.Value), [new("CanGrow", "true")])));
        var printed = await PrintedReport.RenderAsync(doc.SaveDesign(new()),
            JsonSerializer.Deserialize<JsonElement>("""{"rows":[],"subreports":{"Lines":[{"line.item":"Pear"},{"line.item":"Plum"}]}}"""));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.True(pdf.NumberOfPages > 1);
        Assert.All(pdf.GetPages(), page => Assert.Single(page.GetWords(), w => w.Text == "Heading"));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1450, false)]
    [InlineData(20, true)]
    [InlineData(1450, true)]
    public async Task TablelessReportKeepsItsTitleAboveTheHeaderAndReservesTheHeaderOnTheFooterPage(int top, bool caption)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateBlank());
        int Section(string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        foreach (var (band, text) in new[] { ("Report header", "ReportStart"), ("Details", "LineA"), ("Report footer", "FooterAnchor") })
            doc = ReportDocument.Open(doc.InsertControl(new("", Section(band), "Text", text, new(100, 0, 1800, 200), text)));
        int header = Section("Page header");
        if (caption)
            doc = ReportDocument.Open(doc.InsertControl(new("", header, "Text", "RptStudioPageHeading1", new(100, top, 1800, 200), "Heading")));
        else if (top > 0)
        {
            doc = ReportDocument.Open(doc.InsertControl(new("", header, "Text", "Spacer", new(0, top, 100, 200), "Spacer")));
            doc = ReportDocument.Open(doc.DeleteControl(doc.Layout.Sections[header].Objects.Single().Id));
        }
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: Section("Report footer")), [new("NewPageBefore", "true")])));
        var input = JsonSerializer.SerializeToElement(new { });
        var printed = await PrintedReport.RenderAsync(doc.SaveDesign(new()), input);
        Assert.Empty(printed.Warnings);
        using var visible = PdfDocument.Open(printed.Pdf);
        var suppressed = doc.SetObjectFormat(new(new("", Section: header), [new("SectionSuppress", "true")]));
        using var hidden = PdfDocument.Open((await PrintedReport.RenderAsync(suppressed, input)).Pdf);
        Assert.Equal(2, visible.NumberOfPages);
        Assert.Equal(2, hidden.NumberOfPages);
        if (caption)
        {
            double first = Baseline(visible, 1, "Heading");
            double second = Baseline(visible, 2, "Heading");
            Assert.Equal(doc.Layout.Sections[Section("Report header")].HeightTwips / 20d, second - first, 2);
            Assert.True(Baseline(visible, 1, "ReportStart") > first);
            Assert.True(first > Baseline(visible, 1, "LineA"));
            Assert.True(second > Baseline(visible, 2, "FooterAnchor"));
            Assert.All(hidden.GetPages(), page => Assert.DoesNotContain(page.GetWords(), w => w.Text == "Heading"));
            var clear = ReportDocument.Open(doc.DeleteControl(doc.Layout.Sections[header].Objects.Single().Id));
            var off = clear.SetObjectFormat(new(new("", Section: header), [new("SectionSuppress", "true")]));
            using var empty = PdfDocument.Open((await PrintedReport.RenderAsync(off, input)).Pdf);
            Assert.Equal(Baseline(empty, 1, "ReportStart"), Baseline(visible, 1, "ReportStart"), 2);
            Assert.Equal(Baseline(empty, 1, "ReportStart"), Baseline(hidden, 1, "ReportStart"), 2);
        }
        double Baseline(PdfDocument pdf, int page, string text) =>
            pdf.GetPage(page).GetWords().Single(w => w.Text == text).Letters[0].StartBaseLine.Y;
        double height = doc.Layout.Sections[header].HeightTwips / 20d;
        Assert.Equal(Baseline(hidden, 1, "ReportStart"), Baseline(visible, 1, "ReportStart"), 2);
        Assert.Equal(height, Baseline(hidden, 1, "LineA") - Baseline(visible, 1, "LineA"), 2);
        Assert.Equal(height, Baseline(hidden, 2, "FooterAnchor") - Baseline(visible, 2, "FooterAnchor"), 2);
    }
}
