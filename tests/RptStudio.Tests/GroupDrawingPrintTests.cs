using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class GroupDrawingPrintTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private const int Guide = 0xC000A0, Frame = 0x1870B8;

    [Fact]
    public async Task GroupDrawingsFollowTheFooterOfEachGroupWithoutMovingTheRows()
    {
        var source = Fixture("GroupDrawings.rpt");
        var layout = ReportDocument.Open(source).Layout;
        var group = Assert.Single(layout.Groups);
        foreach (var name in new[] { "GroupGuide", "GroupFrame" })
        {
            var obj = Assert.Single(layout.Sections[group.HeaderSection].Objects, o => o.Name == name);
            Assert.Equal("Group footer 0", layout.Sections[obj.Stroke!.EndSection!.Value].Name);
            Assert.Equal(180, obj.Stroke.EndBottom);
        }

        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var baseline = ReportDocument.Open(Fixture("BasicSyntax.rpt"))
            .InsertGroup(new("", "customer.tier", "Ascending", "customer.credit_limit"));
        using var original = PdfDocument.Open((await PrintedReport.RenderAsync(baseline, rows.RootElement)).Pdf);
        var printed = await PrintedReport.RenderAsync(source, rows.RootElement);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Matches(@"(?s)\bKey\b.*\bBirch\b.*\b50\.00\b.*\bStrategic\b.*\bAlpha\b.*\bCedar\b.*\b75\.00\b", text);
        // Compare physical text glyphs as well as the group membership and totals.
        var plainPage = Assert.Single(original.GetPages());
        Assert.Equal(plainPage.Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)),
            page.Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)));
        AssertGroup(page, 84.1, 118.1);
        AssertGroup(page, 126.1, 172.1);
        Assert.Equal(2, Paths(page, Guide).Length);
    }

    [Fact]
    public async Task AGroupOverPageBreaksDrawsAClosedPieceOnEveryPage()
    {
        using var source = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var rows = source.RootElement.GetProperty("rows").EnumerateArray().ToArray();
        var many = JsonSerializer.SerializeToElement(Enumerable.Range(0, 122).Select(i => rows[i % rows.Length]));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(Fixture("GroupDrawings.rpt"), many)).Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        // Key fits onto the first page. Strategic starts there and ends on page three: its
        // drawings reach the page footer (775) on page 1, cover the body of page 2 below the
        // page header (52.1) and end 9pt into its footer on page 3. SAP SP40 prints the frame
        // at the same places for these rows (SAP case Base122). The guide's pieces are
        // RptStudio's own layout: SAP prints this fixture's guide as a point at its start.
        var first = pdf.GetPage(1);
        AssertGroup(first, 84.1, 598.1);
        AssertGroup(first, 606.1, 775);
        AssertGroup(pdf.GetPage(2), 52.1, 775);
        AssertGroup(pdf.GetPage(3), 52.1, 169.1);
        foreach (var (page, pieces) in pdf.GetPages().Zip(new[] { 2, 1, 1 }))
        {
            Assert.Equal(pieces, Paths(page, Guide).Length);
            Assert.Equal(pieces * 4, Paths(page, Frame).Length);
        }
    }

    [Fact]
    public async Task EmptyDataRetainsTheFallbackGroupDrawing()
    {
        var data = JsonSerializer.SerializeToElement(Array.Empty<object>());
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(Fixture("GroupDrawings.rpt"), data)).Pdf);
        AssertGroup(Assert.Single(pdf.GetPages()), 84.1, 87.1);
    }

    [Fact]
    public async Task SuppressedGroupDoesNotBorrowTheNextVisibleGuide()
    {
        var report = ReadModel();
        var guide = Assert.Single(report.Sections.SelectMany(s => s.Objects).OfType<LineObject>(), o => o.EndSection != null);
        guide.SuppressFormula = "{customer.tier} = \"Key\"";
        var rendered = await RenderModel(report);
        using var pdf = PdfDocument.Open(rendered.Pdf);
        var page = Assert.Single(pdf.GetPages());
        Assert.Single(Paths(page, Guide));
        AssertFrame(page, 84.1, 118.1);
        AssertGroup(page, 126.1, 172.1);
    }

    [Fact]
    public async Task EndpointExactlyAtAFractionalFooterEdgePrintsInEveryGroup()
    {
        var report = ReadModel();
        var footer = report.Sections.Single(s => s.Type == SectionType.GroupFooter);
        footer.HeightTwips = 313;
        var guide = report.Sections.SelectMany(s => s.Objects).OfType<LineObject>().Single(s => s.EndSection == footer);
        guide.EndBottomTwips = footer.HeightTwips;

        using var pdf = PdfDocument.Open((await RenderModel(report)).Pdf);
        var page = Assert.Single(pdf.GetPages());
        var lines = Paths(page, Guide).OrderByDescending(p => p.Top).ToArray();
        Assert.Equal(2, lines.Length);
        // This 15.65 pt footer rounds slightly differently after one and two detail rows.
        Assert.InRange(page.Height - lines[0].Bottom, 124.74, 124.76);
        Assert.InRange(page.Height - lines[1].Bottom, 179.39, 179.41);
        AssertFrame(page, 84.1, 118.1);
        AssertFrame(page, 126.75, 172.75);
    }

    [Fact]
    public async Task ASpanningFillPaintsBehindGroupNamesAndDetailText()
    {
        var report = ReadModel();
        var box = report.Sections.SelectMany(s => s.Objects).OfType<BoxObject>().Single(o => o.EndSection != null);
        box.Bounds = box.Bounds with { Left = 0, Width = 2000, Top = 0 };
        box.Format = box.Format with { BackColor = "#FFF2A6" };
        var printed = await RenderModel(report);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var fills = page.Paths.Where(p => p.IsFilled && p.FillColor != null && ColorMatches(p.FillColor.ToRGBValues(), 0xfff2a6))
            .Select(p => p.GetBoundingRectangle()!.Value).OrderByDescending(p => p.Top).ToArray();
        Assert.Equal(2, fills.Length);
        Assert.True(Near(page.Height - fills[0].Top, 82.1) && Near(page.Height - fills[0].Bottom, 118.1));
        Assert.True(Near(page.Height - fills[1].Top, 124.1) && Near(page.Height - fills[1].Bottom, 172.1));

        using var raster = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, 1).Image);
        double scale = raster.Height / page.Height;
        foreach (string text in new[] { "Key", "Birch", "Strategic", "Alpha", "Cedar" })
        {
            var word = page.GetWords().First(w => w.Text == text && w.BoundingBox.Left < 50);
            var bounds = word.BoundingBox;
            int foreground = 0, background = 0;
            for (int y = (int)((page.Height - bounds.Top) * scale); y < (int)((page.Height - bounds.Bottom) * scale); y++)
                for (int x = (int)(bounds.Left * scale); x < (int)(bounds.Right * scale); x++)
                {
                    var pixel = raster.GetPixel(x, y);
                    if (pixel.Red < 96 && pixel.Green < 96 && pixel.Blue < 96) foreground++;
                    if (pixel.Red == 255 && pixel.Green == 242 && pixel.Blue == 166) background++;
                }
            Assert.True(foreground > 8 && background > 8, $"Expected visible {text} over the group's yellow fill.");
        }
    }

    [Fact]
    public async Task NewPageBeforeStartsEachCompleteGroupOnItsOwnPage()
    {
        var report = ReadModel();
        SetHeaderFormat(report, newPageBefore: true);
        var plain = ReadModel();
        SetHeaderFormat(plain, newPageBefore: true);
        plain.Sections.Single(s => s.Type == SectionType.GroupHeader).Objects.RemoveAll(o => o is ShapeObject);
        using var pdf = PdfDocument.Open((await RenderModel(report)).Pdf);
        using var baseline = PdfDocument.Open((await RenderModel(plain)).Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        Assert.Equal(2, baseline.NumberOfPages);
        AssertGroup(pdf.GetPage(1), 84.1, 118.1);
        AssertGroup(pdf.GetPage(2), 54.1, 100.1);
        Assert.Contains("Birch", pdf.GetPage(1).Text);
        Assert.DoesNotContain("Cedar", pdf.GetPage(1).Text);
        Assert.Contains("Cedar", pdf.GetPage(2).Text);
        Assert.DoesNotContain("Birch", pdf.GetPage(2).Text);
        foreach (var page in pdf.GetPages())
        {
            Assert.Single(Paths(page, Guide));
            Assert.Equal(baseline.GetPage(page.Number).Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)),
                page.Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnverifiedGroupBandFormatsPreserveLocalDrawingGeometry(bool underlay)
    {
        var report = ReadModel();
        SetHeaderFormat(report, underlay: underlay, suppressBlank: !underlay);
        var printed = await RenderModel(report);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var guides = Paths(Assert.Single(pdf.GetPages()), Guide);
        Assert.Equal(2, guides.Length);
        Assert.All(guides, guide => Assert.True(Near(guide.Height, 3)));
    }

    private static void SetHeaderFormat(ReportDefinition report, bool underlay = false, bool suppressBlank = false, bool newPageBefore = false)
    {
        int i = report.Sections.FindIndex(s => s.Type == SectionType.GroupHeader);
        var section = report.Sections[i];
        report.Sections[i] = new Section { Type = section.Type, GroupLevel = section.GroupLevel, HeightTwips = section.HeightTwips,
            Objects = section.Objects, Underlay = underlay, SuppressBlank = suppressBlank, NewPageBefore = newPageBefore };
    }

    private static ReportDefinition ReadModel()
    {
        using var input = new MemoryStream(Fixture("GroupDrawings.rpt"));
        return RptParser.Parse(input).Report!;
    }

    private static async Task<PrintedReport> RenderModel(ReportDefinition report)
    {
        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        return await ModelPrinter.RenderAsync(report, PrintData.Read(rows.RootElement, report), new HashSet<string>());
    }

    [Fact]
    public async Task EditedFooterOffsetMovesBothPrintedFramesByThreePoints()
    {
        var doc = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        var box = doc.Layout.Sections[2].Objects.Single(o => o.Name == "GroupFrame");
        var saved = doc.SetDrawingDestination(new(box.Id, 4, 240));
        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(saved, rows.RootElement)).Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertFrame(page, 84.1, 121.1);
        AssertFrame(page, 126.1, 175.1);
    }

    private static void AssertGroup(Page page, double top, double bottom)
    {
        Assert.Contains(Paths(page, Guide), p => Near(p.Left, 72) && Near(p.Right, 72)
            && Near(page.Height - p.Top, top) && Near(page.Height - p.Bottom, bottom));
        AssertFrame(page, top, bottom);
    }

    private static void AssertFrame(Page page, double top, double bottom)
    {
        var edges = Paths(page, Frame);
        foreach (int x in new[] { 90, 114 })
            Assert.Contains(edges, p => Near(p.Left, x) && Near(p.Right, x)
                && Near(page.Height - p.Top, top) && Near(page.Height - p.Bottom, bottom));
        foreach (double y in new[] { top, bottom })
            Assert.Contains(edges, p => Near(p.Left, 90) && Near(p.Right, 114)
                && Near(page.Height - p.Top, y) && Near(page.Height - p.Bottom, y));
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) <= .1;

    private static PdfRectangle[] Paths(Page page, int rgb) => page.Paths
        .Where(p => p.IsStroked && p.StrokeColor != null && ColorMatches(p.StrokeColor.ToRGBValues(), rgb))
        .Select(p => p.GetBoundingRectangle()!.Value).ToArray();

    private static bool ColorMatches((double R, double G, double B) c, int rgb) =>
        Math.Abs(c.R * 255 - (rgb >> 16)) < 1 && Math.Abs(c.G * 255 - ((rgb >> 8) & 255)) < 1
        && Math.Abs(c.B * 255 - (rgb & 255)) < 1;
}
