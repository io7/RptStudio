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
    public async Task LegacyHorizontalGuidesStayAtTheTopWhileFramesFollowTheirGroupFooter()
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
        // SP40 H1 (review of PR #141 at 676fdb5, print-regression/sp40/H1/sap.pdf).
        // The two guide endpoints have the same x. Only the frame reaches the footer.
        AssertFrame(page, 84.1, 118.1);
        AssertFrame(page, 126.1, 172.1);
        AssertLines(page, Guide, (84.1, 84.1), (126.1, 126.1));
    }

    [Theory]
    [InlineData("GroupDrawings.rpt", 3, 445)]
    [InlineData("GroupDrawingsSpan.rpt", 8, 600)]
    [InlineData("GroupDrawings.rpt", 122, 360)]
    public async Task IndentingTheTableMovesEachPieceOfTheGroupDrawingSideways(string fixture, int count, int indent)
    {
        var source = Fixture(fixture);
        // Use an upright guide in both designs. Moving a legacy horizontal guide
        // with a footer destination changes its direction when the file is saved.
        if (fixture == "GroupDrawings.rpt")
            source = SpanningDrawingRecordTests.SetTail(source, "GroupGuide", 4, 720, 180, word: 0);
        var doc = ReportDocument.Open(source);
        var edits = new DesignChanges();
        foreach (var item in doc.Layout.Sections.SelectMany(s => s.Objects))
            edits.Bounds[item.Id] = item.Bounds with { Left = item.Bounds.Left + indent };

        var rows = CustomerGroups(count);
        using var original = PdfDocument.Open((await PrintedReport.RenderAsync(source, rows)).Pdf);
        using var moved = PdfDocument.Open((await PrintedReport.RenderAsync(doc.SaveDesign(edits), rows)).Pdf);
        Assert.Equal(original.NumberOfPages, moved.NumberOfPages);
        foreach (var page in original.GetPages())
        {
            var shifted = moved.GetPage(page.Number);
            Assert.Equal(page.Letters.Select(l => (l.Value, l.StartBaseLine.Y)), shifted.Letters.Select(l => (l.Value, l.StartBaseLine.Y)));
            Assert.NotEmpty(Paths(page, Frame));
            foreach (var color in new[] { Frame, Guide })
            {
                var expected = Paths(page, color);
                var actual = Paths(shifted, color);
                Assert.Equal(expected.Length, actual.Length);
                foreach (var edge in expected)
                    Assert.Contains(actual, p => Near(p.Left, edge.Left + indent / 20d) && Near(p.Right, edge.Right + indent / 20d)
                        && Near(p.Top, edge.Top) && Near(p.Bottom, edge.Bottom));
            }
        }
    }

    [Theory]
    [InlineData(0, 720)]  // An upright guide reaches the footer.
    [InlineData(1, 1440)] // Conflicting width and right. Preserve the previous print pending SP40 evidence.
    public async Task UprightGuidesAndGuidesWithConflictingWidthsStillFollowTheGroupFooter(int word, int right)
    {
        var source = SpanningDrawingRecordTests.SetTail(Fixture("GroupDrawings.rpt"), "GroupGuide", 4, right, 180, word: word);
        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(source, rows.RootElement)).Pdf);
        AssertLines(Assert.Single(pdf.GetPages()), Guide, (84.1, 118.1), (126.1, 172.1));
    }

    [Fact]
    public async Task AGroupOverPageBreaksDrawsAClosedPieceOnEveryPage()
    {
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(Fixture("GroupDrawings.rpt"), CustomerGroups(122))).Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        // Key fits onto the first page. Strategic starts there and ends on page three: its
        // frame reaches the page footer (775) on page 1, covers the body of page 2 below the
        // page header (52.1) and ends 9pt into its footer on page 3. SAP SP40 prints the frame
        // at the same places for these rows (SAP case Base122).
        var first = pdf.GetPage(1);
        AssertFrame(first, 84.1, 598.1);
        AssertFrame(first, 606.1, 775);
        AssertFrame(pdf.GetPage(2), 52.1, 775);
        AssertFrame(pdf.GetPage(3), 52.1, 169.1);
        // Base122 (R-006 round 6) prints the word-1 guide as a point for each group
        // on the first page. No part of the guide appears on the following pages.
        AssertLines(first, Guide, (84.1, 84.1), (606.1, 606.1));
        foreach (var (page, pieces) in pdf.GetPages().Zip(new[] { 2, 1, 1 }))
        {
            if (page.Number > 1) Assert.Empty(Paths(page, Guide));
            Assert.Equal(pieces * 4, Paths(page, Frame).Length);
        }
    }

    [Theory]
    // SP40 case F1__long (review of PR #141 at 676fdb5, native-format-vs-sap/sap/m3-modes):
    // F1.rpt, which is this fixture with two short horizontal lines added in the group header
    // that move no section, printed with 90 Strategic rows and one Key row. SAP draws the
    // frame over pages 1 and 2 and the guide as a point at 84.1 and 126.1, nothing on page 2.
    [InlineData("long", new[] { 84.1, 118.1, 126.1, 775, 52.1, 517.1 })]
    // SP40 case S2-head-x60 (review of PR #141 at f71025b, print-regression/sp40): the fixture
    // with the page header's ColHeadBar ended in the page footer at 500 twips, written by this
    // build byte for byte as SAP printed it (edits/S2-head.rpt), and CustomerGroups.json
    // repeated to 60 rows. SAP draws the guide as a point at 84.1 and 354.1, nothing on page 2,
    // and the frame from 84.1 to 346.1 and from 354.1 to 775 on page 1 and from 52.1 to 145.1
    // on page 2.
    [InlineData("x60", new[] { 84.1, 346.1, 354.1, 775, 52.1, 145.1 })]
    public async Task AGuideSapReadsAsHorizontalGetsNoPieceOnTheNextPage(string rows, double[] frame)
    {
        byte[] report = Fixture("GroupDrawings.rpt");
        JsonElement data = LongGroupRows();
        if (rows == "x60")
        {
            var doc = ReportDocument.Open(report);
            int pageFooter = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page footer");
            report = doc.SetDrawingDestination(new(doc.Layout.Sections[1].Objects.Single(o => o.Name == "ColHeadBar").Id, pageFooter, 500));
            data = CustomerGroups(60);
        }
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, data)).Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        AssertFrame(pdf.GetPage(1), frame[0], frame[1]);
        AssertFrame(pdf.GetPage(1), frame[2], frame[3]);
        AssertFrame(pdf.GetPage(2), frame[4], frame[5]);
        Assert.Equal(8, Paths(pdf.GetPage(1), Frame).Length);
        Assert.Equal(4, Paths(pdf.GetPage(2), Frame).Length);
        AssertLines(pdf.GetPage(1), Guide, (frame[0], frame[0]), (frame[2], frame[2]));
        Assert.Empty(Paths(pdf.GetPage(2), Guide));
    }

    // The archived S2 designs have different local heights but both end 500 twips
    // into the same footer. In S0 the box ends in its own row.
    [Theory]
    [InlineData("local")]
    [InlineData("edited")]
    [InlineData("stored")]
    public async Task APageHeaderBackgroundFollowsItsStoredFooterOnEveryPage(string variant)
    {
        var rows = CustomerGroups(60);
        var source = Fixture("GroupDrawings.rpt");
        PrintedReport printed;
        if (variant == "stored")
        {
            var report = ReadModel();
            var background = PageBackground(report);
            background.EndSection = report.Sections.Single(s => s.Type == SectionType.PageFooter);
            background.EndBottomTwips = 500;
            Assert.Equal(300, background.Bounds.Height);
            printed = await ModelPrinter.RenderAsync(report, PrintData.Read(rows, report), new HashSet<string>());
        }
        else
        {
            if (variant == "edited")
            {
                var doc = ReportDocument.Open(source);
                var box = doc.Layout.Sections[1].Objects.Single(o => o.Name == "ColHeadBar");
                int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page footer");
                source = doc.SetDrawingDestination(new(box.Id, footer, 500));
            }
            printed = await PrintedReport.RenderAsync(source, rows);
        }
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        foreach (var page in pdf.GetPages())
        {
            var box = BackgroundBounds(page);
            double top = page.Number == 1 ? 65.1 : 35.1;
            Assert.True(Near(box.Left, 36) && Near(box.Right, 559.35));
            Assert.True(Near(page.Height - box.Top, top));
            double bottom = variant == "local" ? top + 15 : 800;
            Assert.Equal(bottom, page.Height - box.Bottom, .1);
            using var raster = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, page.Number).Image);
            double scale = raster.Height / page.Height;
            bool Filled(int y)
            {
                var pixel = raster.GetPixel((int)(50 * scale), (int)(y * scale));
                return pixel is { Red: 95, Green: 58, Blue: 31 };
            }
            Assert.Equal(variant != "local", Filled(455));
            Assert.Equal(variant != "local", Filled(789));
            Assert.False(Filled(802));
        }
    }

    [Theory]
    [InlineData("other-section")]
    [InlineData("suppressed-footer")]
    [InlineData("conditional-footer")]
    [InlineData("ambiguous")]
    [InlineData("outside-footer")]
    [InlineData("extend-to-bottom")]
    [InlineData("outline")]
    [InlineData("shadow")]
    public async Task UnmeasuredPageBoxesKeepTheirLocalHeight(string variant)
    {
        var report = ReadModel();
        var box = PageBackground(report);
        if (variant is "suppressed-footer" or "conditional-footer")
        {
            int footer = report.Sections.FindIndex(s => s.Type == SectionType.PageFooter);
            report.Sections[footer] = new Section
            {
                Type = SectionType.PageFooter, HeightTwips = 600, Suppress = variant == "suppressed-footer",
                SuppressFormula = variant == "conditional-footer" ? "PageNumber = 2" : null
            };
        }
        if (variant == "ambiguous")
        {
            var header = report.Sections.Single(s => s.Type == SectionType.PageHeader);
            header.Objects.Add(new BoxObject { Name = "Duplicate", Bounds = box.Bounds, Format = box.Format with { BackColor = "#147FB2" } });
        }
        box.EndSection = report.Sections.Single(s => s.Type == (variant == "other-section" ? SectionType.Details : SectionType.PageFooter));
        box.EndBottomTwips = variant == "outside-footer" ? box.EndSection.HeightTwips + 1 : 500;
        box.ExtendToBottomOfSection = variant == "extend-to-bottom";
        if (variant == "outline") box.Format = box.Format with { BorderTop = 1, BorderRight = 1, BorderBottom = 1, BorderLeft = 1 };
        if (variant == "shadow") box.Format = box.Format with { DropShadow = true };
        using var pdf = PdfDocument.Open((await RenderModel(report)).Pdf);
        var bounds = BackgroundBounds(Assert.Single(pdf.GetPages()));
        Assert.Equal(15, bounds.Height, .1);
    }

    [Fact]
    public async Task ABackgroundUsesTheFooterOffsetWithoutAnyGroupDrawings()
    {
        var report = ReadModel();
        foreach (var drawing in report.Sections.SelectMany(s => s.Objects).OfType<ShapeObject>())
            drawing.EndSection = null;
        var box = PageBackground(report);
        box.EndSection = report.Sections.Single(s => s.Type == SectionType.PageFooter);
        box.EndBottomTwips = 120;
        using var pdf = PdfDocument.Open((await RenderModel(report)).Pdf);
        var page = Assert.Single(pdf.GetPages());
        Assert.Equal(781, page.Height - BackgroundBounds(page).Bottom, .1);
    }

    private static BoxObject PageBackground(ReportDefinition report) =>
        report.Sections.Single(s => s.Type == SectionType.PageHeader).Objects.OfType<BoxObject>().Single();

    private static PdfRectangle BackgroundBounds(Page page) =>
        Assert.Single(page.Paths, p => p.IsFilled && p.FillColor != null && ColorMatches(p.FillColor.ToRGBValues(), 0x5f3a1f))
            .GetBoundingRectangle()!.Value;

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
        // SAP SP40 printed this report with New Page Before on other rows (R-006 round 3,
        // parity/neighbours/NPBTop/sap.pdf): the report header alone on page 1, and each group
        // from 54.1 under the page header. The pieces' ends here are RptStudio's own layout.
        Assert.Equal(3, pdf.NumberOfPages);
        Assert.Equal(3, baseline.NumberOfPages);
        Assert.Empty(pdf.GetPage(1).Letters);
        Assert.Empty(Paths(pdf.GetPage(1), Guide));
        AssertGroup(pdf.GetPage(2), 54.1, 88.1);
        AssertGroup(pdf.GetPage(3), 54.1, 100.1);
        Assert.Contains("Birch", pdf.GetPage(2).Text);
        Assert.DoesNotContain("Cedar", pdf.GetPage(2).Text);
        Assert.Contains("Cedar", pdf.GetPage(3).Text);
        Assert.DoesNotContain("Birch", pdf.GetPage(3).Text);
        foreach (var page in pdf.GetPages().Skip(1))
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

    [Fact]
    public async Task AGuideAndAFrameEndedAtTheFooterTopFollowTheirGroupOverAPageBreak()
    {
        // SP40 case M3B-x60 (review of PR #141 at 676fdb5, print-regression/sp40/M3B-x60, and
        // at f229c79, print-vs-main-and-sap): GroupGuide and GroupFrame ended in the group
        // footer at 40 twips, written by this build byte for byte as SAP printed it
        // (scenarios/M3B-head.rpt), and CustomerGroups.json repeated to 60 rows. The second
        // group starts on page 1 and ends on page 2. SAP draws both from 84.1 to 339.1 and from
        // 354.1 to the page footer (775) on page 1, and from the page header (52.1) to 138.1
        // on page 2.
        var doc = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        byte[] report = doc.SetDrawingDestination(new(doc.Layout.Sections[2].Objects.Single(o => o.Name == "GroupGuide").Id, 4, 40));
        doc = ReportDocument.Open(report);
        report = doc.SetDrawingDestination(new(doc.Layout.Sections[2].Objects.Single(o => o.Name == "GroupFrame").Id, 4, 40));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, CustomerGroups(60))).Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        AssertGroup(pdf.GetPage(1), 84.1, 339.1);
        AssertGroup(pdf.GetPage(1), 354.1, 775);
        AssertGroup(pdf.GetPage(2), 52.1, 138.1);
        AssertLines(pdf.GetPage(1), Guide, (84.1, 339.1), (354.1, 775));
        AssertLines(pdf.GetPage(2), Guide, (52.1, 138.1));
        Assert.Equal(8, Paths(pdf.GetPage(1), Frame).Length);
        Assert.Equal(4, Paths(pdf.GetPage(2), Frame).Length);
    }

    // CustomerGroups.json's rows repeated to the given count, as in SAP's x60 and Base122 runs.
    private static JsonElement CustomerGroups(int count)
    {
        using var source = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var rows = source.RootElement.GetProperty("rows").EnumerateArray().Select(r => r.Clone()).ToArray();
        return JsonSerializer.SerializeToElement(Enumerable.Range(0, count).Select(i => rows[i % rows.Length]));
    }

    // The rows of SAP's long mode (review of PR #141 at 676fdb5, native-format-vs-sap/tools/
    // LongGroupRows.json): 90 invented Strategic rows and one Key row.
    private static JsonElement LongGroupRows() => JsonSerializer.SerializeToElement(new Dictionary<string, object>
    {
        ["rows"] = Enumerable.Range(0, 90).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = $"Strat{i:00}", ["customer.account_code"] = $"S{i:00}",
            ["customer.tier"] = "Strategic", ["customer.credit_limit"] = 10 + i,
        }).Append(new Dictionary<string, object>
        {
            ["customer.name"] = "Birch", ["customer.account_code"] = "B02", ["customer.tier"] = "Key", ["customer.credit_limit"] = 50,
        }).ToArray(),
    });

    // The vertical 1pt lines of one colour on a page, top to bottom, are stroked 0.5pt right of x 72 (72.5).
    private static void AssertLines(Page page, int rgb, params (double Top, double Bottom)[] pieces)
    {
        var lines = Paths(page, rgb).OrderByDescending(p => p.Top).ToArray();
        Assert.Equal(pieces.Length, lines.Length);
        foreach (var (line, piece) in lines.Zip(pieces))
            Assert.True(Near(line.Left, 72.5) && Near(line.Right, 72.5) && Near(page.Height - line.Top, piece.Top)
                && Near(page.Height - line.Bottom, piece.Bottom), $"Page {page.Number}: line at {line.Left}, {page.Height - line.Top}-{page.Height - line.Bottom} instead of {piece}.");
    }

    private static void AssertGroup(Page page, double top, double bottom)
    {
        Assert.Contains(Paths(page, Guide), p => Near(p.Left, 72.5) && Near(p.Right, 72.5)
            && Near(page.Height - p.Top, top) && Near(page.Height - p.Bottom, bottom));
        AssertFrame(page, top, bottom);
    }

    private static void AssertFrame(Page page, double top, double bottom)
    {
        double st = top + 0.5, sb = bottom - 0.5;
        var edges = Paths(page, Frame);
        foreach (double x in new[] { 90.5, 113.5 })
            Assert.Contains(edges, p => Near(p.Left, x) && Near(p.Right, x)
                && Near(page.Height - p.Top, st) && Near(page.Height - p.Bottom, sb));
        foreach (double y in new[] { st, sb })
            Assert.Contains(edges, p => Near(p.Left, 90.5) && Near(p.Right, 113.5)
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
