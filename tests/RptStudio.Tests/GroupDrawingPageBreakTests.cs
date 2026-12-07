using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

// SAP Crystal Reports SP40 printed these reports and rows with the same coordinates (evidence
// R-006). The fixtures were saved by SAP: a line and five boxes run from 40 twips into the
// group header to 180 twips into the group footer. The boxes close at a page break or not,
// statically or by formula; SAP closes every piece anyway. SAP strokes a line 0.5pt right of
// the bounds RptStudio strokes on and a box 0.5pt inside them, as on a single page, so the
// values below are the bounds.
public sealed class GroupDrawingPageBreakTests
{
    private const int Guide = 0xC000A0, InnerGuide = 0xE00000, InnerFrame = 0x606060;
    // GroupFrame, OpenFrame (close false), FalseFrame (close true, formula false), KeyFrame
    // (close false, formula on the tier) and OddFrame (close true, formula on the page number).
    private static readonly (int Rgb, double Left)[] Frames =
        [(0x1870B8, 90), (0x20A020, 126), (0xE06000, 162), (0x8040C0, 198), (0x008080, 234)];

    [Fact]
    public async Task AGroupOverThreePagesDrawsAClosedPieceOfEveryShapeOnEachPage()
    {
        using var pdf = await Render("GroupDrawingsSpan.rpt", Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        // The piece reaches the page footer (775) and continues below the page header (52.1).
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        AssertPieces(pdf.GetPage(3), (52.1, 229.1), (237.1, 295.1));
    }

    [Fact]
    public async Task AGroupEndingOnAPageLeavesRoomForTheNextGroupToContinue()
    {
        using var pdf = await Render("GroupDrawingsSpan.rpt", Rows(("Key", 40), ("Strategic", 75)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 586.1), (594.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        AssertPieces(pdf.GetPage(3), (52.1, 85.1));
    }

    [Fact]
    public async Task AFooterPrintedAloneOnTheNextPageGetsAPieceFromTheBodyTop()
    {
        using var pdf = await Render("GroupDrawingsSpan.rpt", Rows(("Key", 56), ("Strategic", 3)));
        Assert.Equal(2, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 61.1), (69.1, 127.1));
    }

    [Fact]
    public async Task PageHeaderAndFooterHeightsBoundEveryPiece()
    {
        var report = ReadModel("GroupDrawingsSpan.rpt");
        report.Sections.Single(s => s.Type == SectionType.PageHeader).HeightTwips = 1000;
        report.Sections.Single(s => s.Type == SectionType.PageFooter).HeightTwips = 300;
        using var pdf = await Render(report, Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (117.1, 790));
        AssertPieces(pdf.GetPage(2), (85.1, 790));
        AssertPieces(pdf.GetPage(3), (85.1, 310.1), (318.1, 376.1));
    }

    [Fact]
    public async Task ExtendToBottomOfSectionEndsTheLastPieceAtTheFooterBottom()
    {
        var report = ReadModel("GroupDrawingsSpan.rpt");
        var extended = report.Sections.Single(s => s.Type == SectionType.GroupHeader).Objects.OfType<ShapeObject>()
            .Where(s => s.Bounds.Left is 720 or 1800).ToArray();
        Assert.Equal(2, extended.Length);
        foreach (var shape in extended) shape.ExtendToBottomOfSection = true;
        using var pdf = await Render(report, Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        // The guide and OpenFrame end with the 15pt footer; the other boxes 9pt into it.
        var page = pdf.GetPage(3);
        AssertLine(page, Guide, 72, (52.1, 235.1), (237.1, 301.1));
        AssertBox(page, 0x20A020, 126, (52.1, 235.1), (237.1, 301.1));
        foreach (var (rgb, left) in Frames.Where(f => f.Left != 126))
            AssertBox(page, rgb, left, (52.1, 229.1), (237.1, 295.1));
    }

    [Fact]
    public async Task ARepeatedGroupHeaderStartsThePieceOnItsPage()
    {
        using var pdf = await Render("GroupDrawingsRepeat.rpt", Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (54.1, 775));
        AssertPieces(pdf.GetPage(3), (54.1, 268.1), (276.1, 334.1));
    }

    [Fact]
    public async Task NestedGroupsDrawTheirPiecesIndependently()
    {
        // Key has inner groups of 50, 50 and 30 rows; Strategic one inner group of 3 rows.
        using var pdf = await Render("GroupDrawingsNested.rpt", Rows([("Key", 130), ("Strategic", 3)],
            (tier, i) => tier == "Key" ? (i < 50 ? "K1" : i < 100 ? "K2" : "K3") : "S1"));
        Assert.Equal(3, pdf.NumberOfPages);
        (double, double)[][] outer = [[(84.1, 775)], [(52.1, 775)], [(52.1, 301.6), (309.6, 392.6)]];
        (double, double)[][] inner =
            [[(99.1, 718.6), (724.1, 775)], [(52.1, 625.1), (630.6, 775)], [(52.1, 289.1), (324.6, 380.1)]];
        foreach (var page in pdf.GetPages())
        {
            AssertPieces(page, outer[page.Number - 1]);
            AssertLine(page, InnerGuide, 288, inner[page.Number - 1]);
            AssertBox(page, InnerFrame, 306, inner[page.Number - 1]);
        }
    }

    private static void AssertPieces(Page page, params (double Top, double Bottom)[] pieces)
    {
        AssertLine(page, Guide, 72, pieces);
        foreach (var (rgb, left) in Frames) AssertBox(page, rgb, left, pieces);
    }

    private static void AssertLine(Page page, int rgb, double x, params (double Top, double Bottom)[] pieces)
    {
        var lines = Sides(page, rgb).OrderBy(l => l.Top).ToArray();
        Assert.Equal(pieces.Length, lines.Length);
        foreach (var (line, piece) in lines.Zip(pieces))
            Assert.True(Near(line.Left, x) && Near(line.Right, x) && Near(line.Top, piece.Top) && Near(line.Bottom, piece.Bottom),
                $"Page {page.Number}: line {line} instead of x {x}, {piece}.");
    }

    // Every piece is a closed box: two sides and both edges.
    private static void AssertBox(Page page, int rgb, double left, params (double Top, double Bottom)[] pieces)
    {
        const double width = 24;
        var sides = Sides(page, rgb);
        Assert.Equal(pieces.Length * 4, sides.Length);
        foreach (var (top, bottom) in pieces)
        {
            foreach (double x in new[] { left, left + width })
                Assert.Contains(sides, s => Near(s.Left, x) && Near(s.Right, x) && Near(s.Top, top) && Near(s.Bottom, bottom));
            foreach (double y in new[] { top, bottom })
                Assert.Contains(sides, s => Near(s.Left, left) && Near(s.Right, left + width) && Near(s.Top, y) && Near(s.Bottom, y));
        }
    }

    private static (double Left, double Right, double Top, double Bottom)[] Sides(Page page, int rgb) => page.Paths
        .Where(p => p.IsStroked && p.StrokeColor != null && ColorMatches(p.StrokeColor.ToRGBValues(), rgb))
        .Select(p => p.GetBoundingRectangle()!.Value)
        .Select(r => (r.Left, r.Right, page.Height - r.Top, page.Height - r.Bottom)).ToArray();

    private static bool Near(double a, double b) => Math.Abs(a - b) <= .1;

    private static bool ColorMatches((double R, double G, double B) c, int rgb) =>
        Math.Abs(c.R * 255 - (rgb >> 16)) < 1 && Math.Abs(c.G * 255 - ((rgb >> 8) & 255)) < 1
        && Math.Abs(c.B * 255 - (rgb & 255)) < 1;

    // The invented rows of the SAP runs: names K001.., account codes cycling over seven values.
    private static JsonElement Rows(params (string Tier, int Count)[] groups) =>
        Rows(groups, (tier, i) => $"{tier[0]}{i % 7:00}");

    private static JsonElement Rows((string Tier, int Count)[] groups, Func<string, int, string> code) =>
        JsonSerializer.SerializeToElement(groups.SelectMany(g => Enumerable.Range(0, g.Count).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = $"{g.Tier[0]}{i + 1:000}",
            ["customer.account_code"] = code(g.Tier, i),
            ["customer.tier"] = g.Tier,
            ["customer.credit_limit"] = 10 + i,
        })));

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static ReportDefinition ReadModel(string name)
    {
        using var input = new MemoryStream(Fixture(name));
        return RptParser.Parse(input).Report!;
    }

    private static async Task<PdfDocument> Render(string name, JsonElement rows) =>
        PdfDocument.Open((await PrintedReport.RenderAsync(Fixture(name), rows)).Pdf);

    private static async Task<PdfDocument> Render(ReportDefinition report, JsonElement rows) =>
        PdfDocument.Open((await ModelPrinter.RenderAsync(report, PrintData.Read(rows, report), new HashSet<string>())).Pdf);
}
