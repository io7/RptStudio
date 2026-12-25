using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

// SAP Crystal Reports SP40 prints these reports and rows with the same coordinates, unless a
// test says otherwise; each test names the SAP case or probe it was measured from. The
// fixtures were saved by SAP: a line and five boxes run from 40 twips into the group header
// to 180 twips into the group footer. The boxes close at a page break or not, statically or
// by formula; SAP closes every piece anyway. SAP strokes a 1pt line 0.5pt right of its
// bounds and a 1pt box 0.5pt inside them, as on a single page; the piece bounds passed to
// AssertLine and AssertBox are the object bounds, and those helpers verify the exact SP40
// stroke coordinates.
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
        // SAP case Span3.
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
        // SAP case TwoGroups.
        using var pdf = await Render("GroupDrawingsSpan.rpt", Rows(("Key", 40), ("Strategic", 75)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 586.1), (594.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        AssertPieces(pdf.GetPage(3), (52.1, 85.1));
    }

    // Not measured in Crystal. The frames follow the groups as they do in ascending order.
    [Theory]
    [InlineData("Separate")]
    [InlineData("Together")]
    public async Task GroupsInSpecifiedOrderKeepTheirFrames(string others)
    {
        var report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawingsSpan.rpt"));
        report = GroupOrderPrintTests.SetOrder(report, "Specified", GroupOrderPrintTests.Named(others, GroupOrderPrintTests.Group("Others first", "Equal", "Strategic")));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows(("Key", 75), ("Strategic", 40)))).Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 586.1), (594.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        AssertPieces(pdf.GetPage(3), (52.1, 85.1));
    }

    [Fact]
    public async Task AFooterPrintedAloneOnTheNextPageGetsAPieceFromTheBodyTop()
    {
        // SAP case FooterAlone.
        using var pdf = await Render("GroupDrawingsSpan.rpt", Rows(("Key", 56), ("Strategic", 3)));
        Assert.Equal(2, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 61.1), (69.1, 127.1));
    }

    [Fact]
    public async Task PageHeaderAndFooterHeightsBoundEveryPiece()
    {
        // SAP case Heights: the page header 1000 twips and the page footer 300 twips high.
        var report = ReadModel("GroupDrawingsSpan.rpt");
        report.Sections.Single(s => s.Type == SectionType.PageHeader).HeightTwips = 1000;
        report.Sections.Single(s => s.Type == SectionType.PageFooter).HeightTwips = 300;
        using var pdf = await Render(report, Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (117.1, 790));
        AssertPieces(pdf.GetPage(2), (85.1, 790));
        AssertPieces(pdf.GetPage(3), (85.1, 310.1), (318.1, 376.1));
    }

    // Archived SP40 cases in R-006/round3/parity/neighbours. A conditional footer
    // reserves room even on pages where only the last row bounds the drawing.
    [Theory]
    [InlineData(false, "PageNumber = 1", false, 769.1, 775)] // PFFormulaFirst
    [InlineData(false, "PageNumber = TotalPageCount", false, 775, 775)] // PFFormulaLast
    [InlineData(true, "PageNumber = 1", false, 769.1, 775)] // PFBoxFormulaFirst
    [InlineData(true, "PageNumber mod 2 = 0", false, 775, 772.1)] // PFBoxFormulaEven
    [InlineData(true, "PageNumber = TotalPageCount", false, 775, 775)] // PFBoxFormulaLast
    [InlineData(false, "PageNumber = 1", true, 769.1, 775)] // PFContentFormulaFirst
    public async Task AConditionalPageFooterBoundsOnlyPagesWhereItPrints(
        bool suppress, string formula, bool content, double first, double second)
    {
        var report = WithPageFooter(suppress, formula, content);
        using var pdf = await Render(report, Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, first));
        AssertPieces(pdf.GetPage(2), (52.1, second));
        AssertPieces(pdf.GetPage(3), (52.1, 229.1), (237.1, 295.1));
        Assert.Contains(pdf.GetPage(1).GetWords(), w => w.Text == "K056");
        Assert.Contains(pdf.GetPage(2).GetWords(), w => w.Text == "K057");
        if (content)
        {
            Assert.DoesNotContain(Fills(pdf.GetPage(1), 0x5F3A1F), f => f.Top > 775);
            Assert.Contains(Fills(pdf.GetPage(2), 0x5F3A1F), f => f.Top > 775);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("// Hide the draft")]
    [InlineData("  // PageNumber = 1\r\n \t// Display notes only  ")]
    public async Task AStaticallySuppressedPageFooterFreesItsRoomEvenWithObjects(string? formula)
    {
        // SP40 PFContentSuppressed fits two more rows on each full page.
        var report = WithPageFooter(true, formula, content: true);
        using var pdf = await Render(report, Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 793.1));
        AssertPieces(pdf.GetPage(2), (52.1, 796.1));
        AssertPieces(pdf.GetPage(3), (52.1, 181.1), (189.1, 247.1));
        Assert.Contains(pdf.GetPage(1).GetWords(), w => w.Text == "K058");
        Assert.Contains(pdf.GetPage(2).GetWords(), w => w.Text == "K059");
    }

    [Fact]
    public void AConditionAfterACommentDoesNotReleaseTheHiddenFooterBand()
    {
        var report = WithPageFooter(true, "// An actual condition follows\r{customer.credit_limit} > 0", content: true);
        const string original = "<Report><PageFooter><ReportItems><Rectangle><Visibility><Hidden>true</Hidden></Visibility></Rectangle></ReportItems></PageFooter></Report>";
        string rdl = original;
        PrintPageFooter.Apply(report, ref rdl);
        Assert.Equal(original, rdl);
    }

    [Fact]
    public async Task HidingTheFootersOnlyObjectDoesNotHideTheSection()
    {
        var report = WithPageFooter(false, null, content: true);
        report.Sections.Single(s => s.Type == SectionType.PageFooter).Objects.Single().SuppressFormula = "PageNumber = 1";
        using var pdf = await Render(report, Rows(("Key", 130), ("Strategic", 3)));
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        Assert.DoesNotContain(Fills(pdf.GetPage(1), 0x5F3A1F), f => f.Top > 775);
        Assert.Contains(Fills(pdf.GetPage(2), 0x5F3A1F), f => f.Top > 775);
    }

    [Theory]
    [InlineData("PageNumber = 1 And {customer.credit_limit} > 0")]
    [InlineData("PageNumber = {?FirstPage}")]
    [InlineData("PageNumber + 1")]
    [InlineData("// PageNumber = 1")]
    public void OnlyPageConditionsRestoreAnEmptyFooter(string formula)
    {
        var report = WithPageFooter(false, formula, content: false);
        const string original = "<Report><Body /></Report>";
        string rdl = original;
        Assert.Null(PrintPageFooter.Apply(report, ref rdl));
        Assert.Equal(original, rdl);
    }

    private static ReportDefinition WithPageFooter(bool suppress, string? formula, bool content)
    {
        var report = ReadModel("GroupDrawingsSpan.rpt");
        var footer = new Section { Type = SectionType.PageFooter, HeightTwips = 600, Suppress = suppress, SuppressFormula = formula };
        if (content)
            footer.Objects.Add(new BoxObject { Bounds = new(0, 120, 3000, 300), Format = new() { BackColor = "#5F3A1F" } });
        report.Sections[report.Sections.FindIndex(s => s.Type == SectionType.PageFooter)] = footer;
        return report;
    }

    [Fact]
    public async Task ExtendToBottomOfSectionEndsTheLastPieceAtTheFooterBottom()
    {
        // SAP case Extend: a line and a box (ExtendFrame, green) set to Extend to Bottom of
        // Section, beside GroupFrame, which is not.
        using var pdf = await Render("GroupDrawingsExtend.rpt", Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        (double, double)[][] extended = [[(84.1, 775)], [(52.1, 775)], [(52.1, 235.1), (237.1, 301.1)]];
        (double, double)[][] plain = [[(84.1, 775)], [(52.1, 775)], [(52.1, 229.1), (237.1, 295.1)]];
        foreach (var page in pdf.GetPages())
        {
            // The line and ExtendFrame end with the 15pt footer; GroupFrame 9pt into it.
            AssertLine(page, Guide, 72, extended[page.Number - 1]);
            AssertBox(page, 0x20A020, 126, extended[page.Number - 1]);
            AssertBox(page, 0x1870B8, 90, plain[page.Number - 1]);
            foreach (var (rgb, _) in Frames.Skip(2)) Assert.Empty(Sides(page, rgb));
        }
    }

    [Fact]
    public async Task GrowingDetailRowsMoveThePiecesWithThem()
    {
        // SAP case Growing: the detail name field can grow; every fourth Key row prints three lines.
        using var pdf = await Render("GroupDrawingsGrowing.rpt", Rows([("Key", 90), ("Strategic", 3)],
            (tier, i) => $"{tier[0]}{i % 7:00}", (tier, i) => tier == "Key" && i % 4 == 3 ? $"K{i + 1:000}\r\nsecond\r\nthird" : $"{tier[0]}{i + 1:000}"));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        AssertPieces(pdf.GetPage(3), (52.1, 222.1), (230.1, 288.1));
    }

    [Fact]
    public async Task SuppressedDetailRowsTakeNoRoomInThePieces()
    {
        // SAP case SuppressedDetail: details suppressed when the credit limit is a multiple of 3.
        using var pdf = await Render("GroupDrawingsSuppressedDetail.rpt", Rows(("Key", 160), ("Strategic", 3)));
        Assert.Equal(2, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 673.1), (681.1, 727.1));
    }

    [Fact]
    public async Task AGroupSplitInsideASubreportRunsToTheEndOfThePlacementOnItsFirstPage()
    {
        // SAP case Subreport, page 1: the layout of GroupDrawingsSpan.rpt as a subreport in
        // the details of one parent row. Later pages are not compared: SAP prints the parent's
        // page header above a continued subreport there, and RptStudio does not yet.
        var rows = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = new[] { new Dictionary<string, object>
            {
                ["customer.name"] = "Parent1", ["customer.account_code"] = "P01", ["customer.tier"] = "Key", ["customer.credit_limit"] = 1,
            } },
            ["subreports"] = new Dictionary<string, JsonElement> { ["GroupChild"] = Rows(("Key", 100), ("Strategic", 3)) },
        });
        using var pdf = await Render("GroupDrawingsSubreport.rpt", rows);
        AssertPieces(pdf.GetPage(1), (144.1, 769.1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlankChildFootersCanBreakBetweenSectionsBeforeTheNextParent(bool scoped)
    {
        // R-006 Subreport2. One blank footer fits after the first child's last row.
        // The next one starts page 3. Parent2 and its child align with page 1.
        var rows = SubreportRows([("Key", 100), ("Strategic", 3)], scoped, parents: 2);
        using var pdf = await Render("GroupDrawingsSubreport.rpt", rows);
        Assert.Equal(5, pdf.NumberOfPages);
        foreach (int pageNumber in new[] { 1, 3 })
        {
            var page = pdf.GetPage(pageNumber);
            var parent = Assert.Single(page.GetWords(), w => w.Text == (pageNumber == 1 ? "Parent1" : "Parent2"));
            // PDF text bounds depend on the available font. Both references end at 92.1 pt.
            Assert.InRange(page.Height - parent.BoundingBox.Bottom, 91.1, 93.1);
            Assert.Equal(Enumerable.Range(1, 51).Select(i => $"K{i:000}"), Keys(page));
            Assert.Equal(Enumerable.Range(52, 49).Select(i => $"K{i:000}"), Keys(pdf.GetPage(pageNumber + 1)));
        }
        Assert.Empty(Keys(pdf.GetPage(5)));

        static IEnumerable<string> Keys(Page page) => page.GetWords()
            .Where(w => w.BoundingBox.Left < 90 && Regex.IsMatch(w.Text, @"^K\d{3}$"))
            .OrderByDescending(w => w.BoundingBox.Bottom).Select(w => w.Text);
    }

    // RptStudio controls on either side of the measured case. Keep both sections
    // when there are no child rows, when both fit, and when neither fits.
    [Theory]
    [InlineData(0, 1, 253.4)]
    [InlineData(99, 3, 61.4)]
    [InlineData(102, 3, 121.4)]
    public async Task EmptyChildFootersTakeTheirOwnRoomOncePerParent(int count, int pageNumber, double y)
    {
        var rows = SubreportRows(count == 0 ? [] : [("Key", count), ("Strategic", 3)], parents: 2);
        using var pdf = await Render("GroupDrawingsSubreport.rpt", rows);
        var page = pdf.GetPage(pageNumber);
        var parent = Assert.Single(page.GetWords(), w => w.Text == "Parent2");
        Assert.InRange(page.Height - parent.BoundingBox.Bottom, y - 1, y + 1);
        Assert.Equal(count * 2, pdf.GetPages().SelectMany(p => p.GetWords())
            .Count(w => w.BoundingBox.Left < 90 && Regex.IsMatch(w.Text, @"^K\d{3}$")));
    }

    [Theory]
    // SP40 probes NarrowSum and NarrowSumSplit (R-006 round 4): GroupDrawingsSubreport.rpt with
    // the placement 1700 twips wide and the footer sum 1600 twips wide. The converter prints the
    // child in one column and its group footer as one cell that holds the sum. SAP draws the line
    // and GroupFrame to the footers, on the first page of the placement too. The other
    // four boxes are outside the reference PDF's clip, as are the columns to the right.
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANarrowSubreportWhoseOneCellFooterPrintsAValueDrawsToItsFooters(bool split)
    {
        var printed = await PrintedReport.RenderAsync(NarrowSubreport(),
            SubreportRows(split ? [("Key", 100), ("Strategic", 3)] : [("Key", 1), ("Strategic", 2)]));
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = pdf.GetPage(1);
        (double, double)[] pieces = split ? [(144.1, 769.1)] : [(144.1, 178.1), (186.1, 232.1)];
        AssertLine(page, Guide, 72, pieces);
        AssertBox(page, Frames[0].Rgb, Frames[0].Left, pieces);
        foreach (var (rgb, _) in Frames.Skip(1)) Assert.Empty(Sides(page, rgb));
        Assert.Equal(split ? new[] { "5,950.00", "33.00" } : ["10.00", "21.00"], FooterValues(pdf.GetPage(split ? 2 : 1)));
    }

    // RptStudio controls. The field's edge determines where the values end,
    // not the width of the child placement or the detail column.
    [Theory]
    [InlineData(1460, 1700)]
    [InlineData(1600, 1600)]
    [InlineData(1501, 1750)]
    public async Task NarrowTotalsUseTheStoredFieldWidth(int fieldWidth, int placementWidth)
    {
        var report = NarrowSubreport(fieldWidth: fieldWidth, placementWidth: placementWidth);
        var printed = await PrintedReport.RenderAsync(report, SubreportRows([("Key", 1), ("Strategic", 2)]));
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        Assert.Equal(["10.00", "21.00"], FooterValues(page, 36 + fieldWidth / 20d));
    }

    [Theory]
    // SP40 probe NarrowCounter (R-006 round 4): as NarrowSum, with the footer sum replaced by a
    // print-time counter 1600 twips wide. SAP prints 1.00 and 2.00 and draws the line and
    // GroupFrame to the footers, as in NarrowSum. The print clock case is RptStudio's own: its
    // clock is pinned at 09:41, and its pieces are the counter's.
    [InlineData("WhilePrintingRecords;\r\nNumberVar pvCounter;\r\npvCounter := pvCounter + 1;\r\npvCounter", "1.00", "2.00")]
    [InlineData("WhilePrintingRecords;\r\nHour(PrintTime) * 100 + Minute(PrintTime)", "941.00", "941.00")]
    public async Task APrintTimeFormulaInANarrowSubreportsOneCellFooterPrintsItsValues(string formula, string first, string second)
    {
        var printed = await PrintedReport.RenderAsync(NarrowSubreport(formula), SubreportRows([("Key", 1), ("Strategic", 2)]));
        Assert.DoesNotContain(printed.Warnings, w => w.StartsWith("Print variables", StringComparison.Ordinal));
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        Assert.Equal([first, second], FooterValues(page));
        (double, double)[] pieces = [(144.1, 178.1), (186.1, 232.1)];
        AssertLine(page, Guide, 72, pieces);
        AssertBox(page, Frames[0].Rgb, Frames[0].Left, pieces);
    }

    [Fact]
    public async Task ASuppressedGroupFooterEndsTheDrawingsAtTheLastPrintedDetail()
    {
        // SP40 SuppressedFooter. The last page holds the end of Key and all of Strategic.
        // The drawings stop at the bottom of each group's own final detail row.
        using var pdf = await Render("GroupDrawingsSuppressedFooter.rpt", Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        AssertPieces(pdf.GetPage(3), (52.1, 220.1), (222.1, 271.1));
    }

    // Controls on the first page. The header starts at 82.1 pt, its guide 2 pt
    // below that. Allow 15 pt for the header and 12 pt for each visible detail.
    [Theory]
    [InlineData(1, 109.1)]
    [InlineData(3, 133.1)]
    [InlineData(56, 769.1)]
    public async Task TheLastDetailClosesItsOwnFrameBeforeTheNextBreak(int count, double bottom)
    {
        using var pdf = await Render("GroupDrawingsSuppressedFooter.rpt", Rows(("Key", count)));
        AssertPieces(pdf.GetPage(1), (84.1, bottom));
        Assert.Equal(count, pdf.GetPages().SelectMany(p => p.GetWords()).Count(w => Regex.IsMatch(w.Text, @"^K\d{3}$")));
    }

    [Fact]
    public async Task TheFirstDetailOnTheNextPageCanCloseAFrame()
    {
        using var pdf = await Render("GroupDrawingsSuppressedFooter.rpt", Rows(("Key", 57)));
        Assert.Equal(2, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 64.1));
        Assert.Contains(pdf.GetPage(2).GetWords(), w => w.Text == "K057");
    }

    [Fact]
    public async Task EachSuppressedFooterUsesItsOwnGroupsLastRow()
    {
        using var pdf = await Render("GroupDrawingsSuppressedFooter.rpt", Rows(("Key", 1), ("Strategic", 2), ("Volume", 3)));
        var page = Assert.Single(pdf.GetPages());
        AssertPieces(page, (84.1, 109.1), (111.1, 148.1), (150.1, 199.1));
    }

    [Fact]
    public async Task APageFooterWithFieldsKeepsDrawingsThatCrossAPageLocal()
    {
        // Not SAP's output: a page footer that holds a database field prints as rows kept at
        // the bottom of each page, which RptStudio does not measure the body against, so a
        // group that crosses a page keeps its local drawings. One on a single page extends.
        var report = ReadModel("GroupDrawingsSpan.rpt");
        var details = report.Sections.Single(s => s.Type == SectionType.Details);
        var field = details.Objects.OfType<FieldObject>().First();
        details.Objects.Remove(field);
        field.Bounds = field.Bounds with { Top = 0 };
        report.Sections.Single(s => s.Type == SectionType.PageFooter).Objects.Add(field);
        using var pdf = await Render(report, Rows(("Key", 130), ("Strategic", 3)));
        var guides = pdf.GetPages().Select(p => Sides(p, Guide)).ToArray();
        Assert.True(guides.Length >= 3, $"{guides.Length} pages.");
        Assert.True(guides[0] is [var start] && start.Bottom - start.Top < 10, "The Key group's guide keeps its local size.");
        Assert.All(guides[1..^1], Assert.Empty);
        Assert.True(guides[^1] is [var strategic] && strategic.Bottom - strategic.Top > 50, "The Strategic group's guide extends on its page.");
    }

    [Fact]
    public async Task AFilledPieceStaysBehindTheTextOfEveryPageItCovers()
    {
        // SAP paints boxes before text (probe DetailsBack of the PR 136 review), so a filled box
        // that spans three pages leaves the group name and every detail row it covers visible.
        var report = ReadModel("GroupDrawingsSpan.rpt");
        var box = report.Sections.Single(s => s.Type == SectionType.GroupHeader).Objects.OfType<BoxObject>().Single(o => o.Bounds.Left == 1080);
        box.Bounds = box.Bounds with { Left = 0, Width = 2000, Top = 0 };
        box.Format = box.Format with { BackColor = "#FFF2A6" };
        var printed = await ModelPrinter.RenderAsync(report, PrintData.Read(Rows(("Key", 130), ("Strategic", 3)), report), new HashSet<string>());
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        foreach (var page in pdf.GetPages())
        {
            var fills = Fills(page, 0xFFF2A6);
            var covered = page.GetWords().Where(w => fills.Any(f => w.BoundingBox.Left >= f.Left - 1 && w.BoundingBox.Right <= f.Right + 1
                && page.Height - w.BoundingBox.Top >= f.Top - 1 && page.Height - w.BoundingBox.Bottom <= f.Bottom + 1)).ToArray();
            Assert.True(covered.Length > (page.Number == 3 ? 10 : 50), $"Page {page.Number}: {covered.Length} words inside the fill.");
            if (page.Number == 1) Assert.Contains(covered, w => w.Text == "Key");
            using var raster = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, page.Number).Image);
            double scale = raster.Height / page.Height;
            foreach (var word in covered)
            {
                int ink = 0, fill = 0;
                for (int y = (int)((page.Height - word.BoundingBox.Top) * scale); y < (int)((page.Height - word.BoundingBox.Bottom) * scale); y++)
                    for (int x = (int)(word.BoundingBox.Left * scale); x < (int)(word.BoundingBox.Right * scale); x++)
                    {
                        var pixel = raster.GetPixel(x, y);
                        if (pixel.Red < 96 && pixel.Green < 96 && pixel.Blue < 96) ink++;
                        if (pixel.Red == 255 && pixel.Green == 242 && pixel.Blue == 166) fill++;
                    }
                Assert.True(ink > 8 && fill > 8, $"Page {page.Number}: {word.Text} is hidden by the fill.");
            }
        }
    }

    [Fact]
    public async Task ARepeatedGroupHeaderStartsThePieceOnItsPage()
    {
        // SAP case RepeatHeader.
        using var pdf = await Render("GroupDrawingsRepeat.rpt", Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (54.1, 775));
        AssertPieces(pdf.GetPage(3), (54.1, 268.1), (276.1, 334.1));
    }

    [Fact]
    public async Task NestedGroupsDrawTheirPiecesIndependently()
    {
        // Key has inner groups of 50, 50 and 30 rows; Strategic one inner group of 3 rows. It
        // repeats Key's first value, so a group is known by its outer value too. SAP case
        // Nested has S1 there; only the value differs, so the positions are the same.
        using var pdf = await Render("GroupDrawingsNested.rpt", Rows([("Key", 130), ("Strategic", 3)],
            (tier, i) => tier == "Key" ? (i < 50 ? "K1" : i < 100 ? "K2" : "K3") : "K1"));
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

    [Fact]
    public async Task AnInnerGroupStartsBelowTheOuterHeaderRepeatedOnItsPage()
    {
        // SAP probe NestedRepeatOuter: GroupDrawingsNested.rpt with the outer group header
        // repeated. The outer pieces start at the repeated shapes; the inner ones below the
        // repeated 15pt band.
        using var pdf = await Render("GroupDrawingsNestedRepeatOuter.rpt", Rows([("Key", 130), ("Strategic", 3)],
            (tier, i) => tier == "Key" ? (i < 50 ? "K1" : i < 100 ? "K2" : "K3") : "S1"));
        Assert.Equal(3, pdf.NumberOfPages);
        (double, double)[][] outer = [[(84.1, 775)], [(54.1, 775)], [(54.1, 340.6), (348.6, 431.6)]];
        (double, double)[][] inner =
            [[(99.1, 718.6), (724.1, 775)], [(67.1, 640.1), (645.6, 775)], [(67.1, 328.1), (363.6, 419.1)]];
        foreach (var page in pdf.GetPages())
        {
            AssertPieces(page, outer[page.Number - 1]);
            AssertLine(page, InnerGuide, 288, inner[page.Number - 1]);
            AssertBox(page, InnerFrame, 306, inner[page.Number - 1]);
        }
    }

    [Fact]
    public async Task AnInnerGroupStartsBelowARepeatedOuterHeaderPrintedAsARowOfCells()
    {
        // SAP probe OuterGridRepeat (review 136 at 2a92ebf, range-diff-correctness/sap-probes):
        // GroupDrawingsNestedRepeatOuter.rpt without the six shapes of its outer header. That
        // header prints its group name as a row of cells, which SAP repeats above the inner
        // pieces on pages 2 and 3, as in NestedRepeatOuter. The outer group draws nothing.
        var report = ReadModel("GroupDrawingsNestedRepeatOuter.rpt");
        OuterHeader(report).Objects.RemoveAll(o => o is ShapeObject);
        using var pdf = await Render(report, NestedRows());
        Assert.Equal(3, pdf.NumberOfPages);
        (double, double)[][] inner =
            [[(99.1, 718.6), (724.1, 775)], [(67.1, 640.1), (645.6, 775)], [(67.1, 328.1), (363.6, 419.1)]];
        foreach (var page in pdf.GetPages())
        {
            Assert.Empty(Sides(page, Guide));
            AssertLine(page, InnerGuide, 288, inner[page.Number - 1]);
            AssertBox(page, InnerFrame, 306, inner[page.Number - 1]);
        }
    }

    [Fact]
    public async Task ARepeatedHeaderWithAnEmptySecondSectionExtendsBothLevels()
    {
        // SAP probe OuterTwoSectionRepeat (review 136 at 2a92ebf, range-diff-correctness/sap-probes):
        // GroupDrawingsNestedRepeatOuter.rpt with an empty second section of 200 twips in its
        // repeated outer header. Outer frames start in the first section. Inner frames
        // resume below both sections, even on pages where the outer header repeats.
        var report = ReadModel("GroupDrawingsNestedRepeatOuter.rpt");
        int header = report.Sections.IndexOf(OuterHeader(report));
        report.Sections.Insert(header + 1, new Section
        {
            Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 200,
            RepeatGroupHeader = report.Sections[header].RepeatGroupHeader
        });
        using var pdf = await Render(report, NestedRows());
        Assert.Equal(3, pdf.NumberOfPages);
        (double, double)[][] inner =
            [[(109.1, 728.6), (734.1, 775)], [(77.1, 662.1), (667.6, 775)], [(77.1, 350.1), (395.6, 451.1)]];
        (double, double)[][] outer = [[(84.1, 775)], [(54.1, 775)], [(54.1, 362.6), (370.6, 463.6)]];
        foreach (var page in pdf.GetPages())
        {
            AssertPieces(page, outer[page.Number - 1]);
            AssertLine(page, InnerGuide, 288, inner[page.Number - 1]);
            AssertBox(page, InnerFrame, 306, inner[page.Number - 1]);
        }
    }

    [Theory]
    [InlineData(1, 80)]
    [InlineData(2, 240)]
    public async Task EmptyRepeatedSectionsMoveAShortGroupsFooterWithItsInnerFrame(int extraRows, int height)
    {
        // Local controls. Adding space in the outer header moves its footer and
        // the entire inner frame down without shifting the start of the outer frame.
        var rows = Rows([("Key", 3)], (_, _) => "K1");
        using var reference = await Render(ReadModel("GroupDrawingsNestedRepeatOuter.rpt"), rows);
        var original = Assert.Single(reference.GetPages());
        var outside = Assert.Single(Sides(original, Guide));
        var inside = Assert.Single(Sides(original, InnerGuide));
        var report = ReadModel("GroupDrawingsNestedRepeatOuter.rpt");
        int header = report.Sections.IndexOf(OuterHeader(report));
        for (int i = 0; i < extraRows; i++)
            report.Sections.Insert(header + 1, new Section
            {
                Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = height, RepeatGroupHeader = true
            });
        using var pdf = await Render(report, rows);
        var page = Assert.Single(pdf.GetPages());
        double shift = extraRows * height / 20.0;
        AssertPieces(page, (outside.Top, outside.Bottom + shift));
        AssertLine(page, InnerGuide, 288, (inside.Top + shift, inside.Bottom + shift));
        AssertBox(page, InnerFrame, 306, (inside.Top + shift, inside.Bottom + shift));
        Assert.Equal(original.GetWords().Select(w => w.Text), page.GetWords().Select(w => w.Text));
    }

    [Fact]
    public async Task InnerFramesResumeBelowARepeatedGroupNameWithCanGrow()
    {
        // SAP probe OuterGridRepeatCanGrow (R-006 round 3, evidence/R-006/round3/sap): OuterGridRepeat
        // with Can Grow on the outer group name. K2 and K3 cross page breaks. They continue
        // at the bottom of the repeated name row. K1 and S1 fit on one page each.
        var report = ReadModel("GroupDrawingsNestedRepeatOuter.rpt");
        var outer = OuterHeader(report);
        outer.Objects.RemoveAll(o => o is ShapeObject);
        var name = outer.Objects.Single(o => o.Name == "GroupName1");
        name.Format = name.Format with { CanGrow = true };
        using var pdf = await Render(report, NestedRows());
        Assert.Equal(3, pdf.NumberOfPages);
        (double, double)[][] inner =
            [[(99.1, 718.6), (724.1, 775)], [(67.1, 640.1), (645.6, 775)], [(67.1, 328.1), (363.6, 419.1)]];
        foreach (var page in pdf.GetPages())
        {
            Assert.Empty(Sides(page, Guide));
            AssertLine(page, InnerGuide, 288, inner[page.Number - 1]);
            AssertBox(page, InnerFrame, 306, inner[page.Number - 1]);
        }
    }

    // The print looks for a division by zero in the formula of the header.
    [Theory]
    [InlineData("100")]
    [InlineData("Sum({customer.credit_limit})")]
    public async Task InnerFramesResumeBelowARepeatedFormulaWithCanGrow(string sum)
    {
        var doc = ReportDocument.Open(Fixture("GroupDrawingsNestedRepeatOuter.rpt"));
        int header = doc.Layout.Sections.ToList().FindIndex(s => s.Objects.Any(o => o.Name == "GroupName1"));
        var bounds = doc.Layout.Sections[header].Objects.Single(o => o.Name == "GroupName1").Bounds;
        while (doc.Layout.Sections[header].Objects is [var first, ..]) doc = ReportDocument.Open(doc.DeleteControl(first.Id));
        doc = ReportDocument.Open(doc.SetScript(new("", "Heading", "Crystal", "String", $"If 100 / {sum} > 0 Then {{customer.tier}} Else \"Other\"")));
        doc = ReportDocument.Open(doc.InsertControl(new("", header, "Field", "HeadingField", bounds) { Binding = "@Heading", BindingKind = "Formula" }));
        int field = doc.Layout.Sections[header].Objects.Single().FormatIndex!.Value;
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(doc.SetObjectFormat(new(new("", field), [new("CanGrow", "true")])), NestedRows())).Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        foreach (var page in pdf.GetPages().Skip(1)) Assert.Equal(2, Sides(page, InnerGuide).Length);
    }

    [Fact]
    public async Task AContinuedFrameClearsThePrintedLinesOfTheRepeatedName()
    {
        // Local layout control. The archived example has Can Grow on but a short name.
        var report = ReadModel("GroupDrawingsNestedRepeatOuter.rpt");
        var outer = OuterHeader(report);
        outer.Objects.RemoveAll(o => o is ShapeObject);
        var name = outer.Objects.Single(o => o.Name == "GroupName1");
        name.Format = name.Format with { CanGrow = true };
        using var pdf = await Render(report, Rows([("Key\nMiddle\nEnding", 75)], (_, _) => "K1"));
        Assert.Equal(2, pdf.NumberOfPages);
        var page = pdf.GetPage(2);
        var guide = Assert.Single(Sides(page, InnerGuide));
        var bottom = page.GetWords().Where(w => w.Text == "Ending" && Near(w.BoundingBox.Left, 36))
            .Select(w => page.Height - w.BoundingBox.Bottom).Single();
        var first = page.GetWords().Where(w => Regex.IsMatch(w.Text, @"^K\d{3}$"))
            .Min(w => page.Height - w.BoundingBox.Top);
        Assert.True(bottom > 67.1 && bottom <= guide.Top && guide.Top < first,
            $"The last header word ends at {bottom}, the frame starts at {guide.Top} and the first detail starts at {first}.");
        AssertBox(page, InnerFrame, 306, (guide.Top, guide.Bottom));
    }

    [Fact]
    public async Task WhereOnlyTheSecondRowOfARepeatedOuterHeaderCanGrowTheInnerFramesContinueBelowBothRows()
    {
        // Probe V4 of the review of a8a7a1f (verify-range-diff-correctness-1/probes):
        // GroupDrawingsNestedRepeatOuter.rpt with a second repeated outer header section that holds
        // the group name again, 1700 twips wide and set to Can Grow. Both rows print as bands. Not
        // SAP's output: SAP was not measured for this header. K2 and K3 cross a page break and
        // continue below the whole repeated header, 15pt and 12pt high (SAP does so below a header
        // of one row that can grow: InnerFramesResumeBelowARepeatedGroupNameWithCanGrow). The outer
        // drawings, in a header of two sections, keep their local size.
        var report = ReadModel("GroupDrawingsNestedRepeatOuter.rpt");
        var outer = OuterHeader(report);
        var name = (FieldObject)outer.Objects.Single(o => o.Name == "GroupName1");
        var second = new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, RepeatGroupHeader = outer.RepeatGroupHeader };
        second.Objects.Add(new FieldObject
        {
            Name = "GroupName1b", FieldName = name.FieldName, Bounds = new(0, 0, 1700, 240), Format = name.Format with { CanGrow = true },
        });
        report.Sections.Insert(report.Sections.IndexOf(outer) + 1, second);
        using var pdf = await Render(report, NestedRows());
        Assert.Equal(3, pdf.NumberOfPages);
        (double, double)[][] outerStubs = [[(84.1, 91.1)], [(54.1, 61.1)], [(54.1, 61.1), (384.6, 391.6)]];
        (double, double)[][] inner = [[(111.1, 730.6), (736.1, 775)], [(79.1, 664.1), (669.6, 775)], [(79.1, 364.1), (411.6, 467.1)]];
        foreach (var page in pdf.GetPages())
        {
            AssertLine(page, Guide, 72, outerStubs[page.Number - 1]);
            AssertLine(page, InnerGuide, 288, inner[page.Number - 1]);
            AssertBox(page, InnerFrame, 306, inner[page.Number - 1]);
        }
    }

    [Fact]
    public async Task AnInnerRepeatedHeaderWithNothingToMarkLeavesTheOuterPiecesWhole()
    {
        // Probe V5 of the review of a8a7a1f (verify-range-diff-correctness-1/probes):
        // GroupDrawingsNestedRepeatOuter.rpt with the inner group header repeated, its drawings
        // removed and a field 1700 twips wide that can grow in their place, so its row cannot be
        // marked. Only groups inside the inner group would lose the top of a continued piece; the
        // outer drawings still start at the repeated outer header and run over every page, as in
        // SAP probe NestedRepeatOuter, which crosses repeated inner headers the same way (SAP probe
        // OuterGridRepeat). Not SAP's output: SAP was not measured with an inner header that repeats.
        var report = ReadModel("GroupDrawingsNestedRepeatOuter.rpt");
        var name = (FieldObject)OuterHeader(report).Objects.Single(o => o.Name == "GroupName1");
        int index = report.Sections.FindIndex(s => s.Type == SectionType.GroupHeader && s.GroupLevel == 1);
        var inner = report.Sections[index];
        report.Sections[index] = new Section
        {
            Type = inner.Type, GroupLevel = inner.GroupLevel, HeightTwips = inner.HeightTwips, KeepTogether = inner.KeepTogether,
            RepeatGroupHeader = true,
            Objects = [.. inner.Objects.Where(o => o is not ShapeObject), new FieldObject
            {
                Name = "InnerGrow", FieldName = name.FieldName, Bounds = new(0, 0, 1700, 240), Format = name.Format with { CanGrow = true },
            }],
        };
        using var pdf = await Render(report, NestedRows());
        Assert.Equal(3, pdf.NumberOfPages);
        (double, double)[][] outer = [[(84.1, 775)], [(54.1, 775)], [(54.1, 365.1), (373.1, 456.1)]];
        foreach (var page in pdf.GetPages())
        {
            AssertPieces(page, outer[page.Number - 1]);
            Assert.Empty(Sides(page, InnerGuide));
        }
    }

    [Theory]
    // SP40 probes PVCount and PVCountTotal (review 136 at 2a92ebf, print-regression/pvprobe):
    // GroupDrawingsSpan.rpt with GroupSum1 replaced by a print-time counter and, in
    // PVCountTotal, the counter times 100 in the report footer. SAP prints 1.00 and 2.00 in
    // the group footers, 200.00 in the report footer, and draws both groups to their footers.
    [InlineData(false)]
    [InlineData(true)]
    public async Task APrintTimeFormulaInTheFooterThatEndsTheDrawingsPrintsItsValues(bool total)
    {
        var doc = ReportDocument.Open(Fixture("GroupDrawingsSpan.rpt"));
        var sections = doc.Layout.Sections.ToList();
        int footer = sections.FindIndex(s => s.Name == "Group footer 0");
        byte[] bytes = doc.DeleteControl(sections[footer].Objects.Single(o => o.Name == "GroupSum1").Id);
        bytes = ReportDocument.Open(bytes).SetScript(new("", "GroupCount", "Crystal", "Number",
            "WhilePrintingRecords;\r\nNumberVar pvCounter;\r\npvCounter := pvCounter + 1;\r\npvCounter"));
        bytes = ReportDocument.Open(bytes).InsertControl(new("", footer, "Field", "GroupCountField", new(0, 0, 1800, 240))
            { BindingKind = "Formula", Binding = "@GroupCount" });
        if (total)
        {
            bytes = ReportDocument.Open(bytes).SetScript(new("", "GroupTotal", "Crystal", "Number",
                "WhilePrintingRecords;\r\nNumberVar pvCounter;\r\npvCounter * 100"));
            bytes = ReportDocument.Open(bytes).InsertControl(new("", sections.FindIndex(s => s.Name == "Report footer"),
                "Field", "GroupTotalField", new(0, 0, 1800, 240)) { BindingKind = "Formula", Binding = "@GroupTotal" });
        }
        var printed = await PrintedReport.RenderAsync(bytes, PvCountRows());
        Assert.DoesNotContain(printed.Warnings, w => w.StartsWith("Print variables", StringComparison.Ordinal));
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        // Only the counter and the total print a number in their fields' column (x 36 to 126). SAP
        // prints each at the right of its field: 1.00 and 2.00 at x 108.5 to 125.9, 200.00 at 98.5 to 125.9.
        var values = page.GetWords().Where(w => w.BoundingBox.Right < 130 && Regex.IsMatch(w.Text, @"^\d+\.\d\d$"))
            .OrderByDescending(w => w.BoundingBox.Bottom).ToArray();
        Assert.Equal(total ? ["1.00", "2.00", "200.00"] : ["1.00", "2.00"], values.Select(w => w.Text));
        Assert.All(values, w => Assert.InRange(w.BoundingBox.Right, 125.4, 126.4));
        AssertPieces(page, (84.1, 190.1), (198.1, 376.1));
    }

    [Theory]
    // SP40 probes of the review of a8a7a1f (fixes-vs-sap/sap): GroupDrawingsSpan.rpt with
    // GroupSum1 replaced by the print-time counter of PVCount, written as a row of cells in
    // which every cell prints, printed with PVCount's rows. FullFooterCounter puts the texts
    // Foot1 to Foot7 under the other seven columns. TwoColumnTotal keeps two detail columns
    // (name and credit limit) and puts the text "Group number" under the first and the
    // counter under the second. SAP prints 1.00 and 2.00 and draws both groups to their
    // footers, as in PVCount.
    [InlineData("FullFooterCounter")]
    [InlineData("TwoColumnTotal")]
    public async Task AFooterInWhichEveryCellPrintsEndsTheDrawings(string probe)
    {
        var printed = await PrintedReport.RenderAsync(FullFooter(probe), PvCountRows());
        Assert.DoesNotContain(printed.Warnings, w => w.StartsWith("Print variables", StringComparison.Ordinal));
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertPieces(page, (84.1, 190.1), (198.1, 376.1));
        var words = page.GetWords().Select(w => w.Text).ToArray();
        Assert.Equal(["1.00", "2.00"], page.GetWords().Where(w => Regex.IsMatch(w.Text, @"^\d\.00$"))
            .OrderByDescending(w => w.BoundingBox.Bottom).Select(w => w.Text));
        if (probe == "TwoColumnTotal") Assert.Equal(2, words.Count(w => w == "Group"));
        else foreach (int n in Enumerable.Range(1, 7)) Assert.Equal(2, words.Count(w => w == $"Foot{n}"));
    }

    [Fact]
    public async Task AFooterInWhichEveryCellPrintsEndsThePiecesOfAGroupOverThreePages()
    {
        // SP40 probe FullFooterCounterSpan (review of a8a7a1f, fixes-vs-sap/sap):
        // FullFooterCounter printed with Span3's rows. SAP draws Span3's pieces.
        var printed = await PrintedReport.RenderAsync(FullFooter("FullFooterCounter"), Rows(("Key", 130), ("Strategic", 3)));
        Assert.DoesNotContain(printed.Warnings, w => w.StartsWith("Print variables", StringComparison.Ordinal));
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        AssertPieces(pdf.GetPage(3), (52.1, 229.1), (237.1, 295.1));
    }

    [Theory]
    // FullFooterCounter with an invented picture under the first column, the counter under the
    // second and texts under the other six (probe PicFirst of the review of 7c674a5,
    // fixes-vs-sap/pic, and V-PicFirst of its fact-checker): every cell prints, and the first
    // holds no text box. No SP40 print on disk has a picture in a group footer, so this layout is
    // unmeasured. The pieces expected here are SP40's where the first cell is a text box: probe
    // FullFooterCounter with PVCount's rows on one page, and FullFooterCounterSpan with Span3's
    // rows over three pages (review of a8a7a1f, fixes-vs-sap/sap). That SP40 draws this layout the
    // same way is an inference. Main prints every drawing here at its local size (V-PicFirst).
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFooterInWhichEveryCellPrintsAndTheFirstHoldsAPictureEndsTheDrawings(bool threePages)
    {
        var printed = await PrintedReport.RenderAsync(PictureFirstFooter(), threePages ? Rows(("Key", 130), ("Strategic", 3)) : PvCountRows());
        Assert.DoesNotContain(printed.Warnings, w => w.StartsWith("Print variables", StringComparison.Ordinal));
        using var pdf = PdfDocument.Open(printed.Pdf);
        if (threePages)
        {
            Assert.Equal(3, pdf.NumberOfPages);
            AssertPieces(pdf.GetPage(1), (84.1, 775));
            AssertPieces(pdf.GetPage(2), (52.1, 775));
            AssertPieces(pdf.GetPage(3), (52.1, 229.1), (237.1, 295.1));
        }
        else AssertPieces(Assert.Single(pdf.GetPages()), (84.1, 190.1), (198.1, 376.1));
        var last = pdf.GetPage(pdf.NumberOfPages);
        // Both footers print their picture, their counter and their texts, as before.
        Assert.Equal(2, last.GetImages().Count());
        Assert.Equal(["1.00", "2.00"], Counters(last));
        var words = last.GetWords().Select(w => w.Text).ToArray();
        foreach (int n in Enumerable.Range(2, 6)) Assert.Equal(2, words.Count(w => w == $"Foot{n}"));
    }

    [Fact]
    public async Task AGrowingFooterOfFilledCellsKeepsItsFill()
    {
        async Task<(double, double, double, double, string)[]> Fills(bool drawings)
        {
            byte[] report = FullFooter("FullFooterCounter", growingText: 3);
            var doc = ReportDocument.Open(report);
            int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
            report = doc.SetObjectFormat(new(new FormatTarget("", Section: footer), [new PropertyEdit("SectionBackColor", "#EFFAF0")]));
            if (!drawings)
                while (ReportDocument.Open(report).Layout.Sections.Where(s => s.Name.StartsWith("Group", StringComparison.Ordinal))
                    .SelectMany(s => s.Objects).FirstOrDefault(o => o.Kind is "Line" or "Box") is { } drawing)
                    report = ReportDocument.Open(report).DeleteControl(drawing.Id);
            using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, PvCountRows())).Pdf);
            return pdf.GetPages().SelectMany(p => p.Paths.Where(x => x.IsFilled && x.FillColor != null).Select(x => (Box: x.GetBoundingRectangle()!.Value, Color: x.FillColor!.ToRGBValues().ToString())))
                .Select(x => (Math.Round(x.Box.Left, 1), Math.Round(x.Box.Bottom, 1), Math.Round(x.Box.Width, 1), Math.Round(x.Box.Height, 1), x.Color)).Order().ToArray();
        }
        var (plain, drawn) = (await Fills(false), await Fills(true));
        Assert.NotEmpty(plain);
        Assert.True(plain.SequenceEqual(drawn), string.Join("\n", plain) + "\n---\n" + string.Join("\n", drawn));
    }

    [Theory]
    [InlineData(null)]
    // Formulas that let the row break between its lines, which then print as separate rows.
    [InlineData("KeepTogether")]
    [InlineData("CanGrow")]
    public async Task AHiddenFooterEndsTheDrawingsBelowALastRowOfCellsThatGrows(string? rule)
    {
        // The fourth Key row prints three lines and is the last of its group. SP40 ends the drawings
        // of a hidden footer at the bottom of the last row (fixed details, NestedGroupDrawingTests).
        // The next group's header starts there, and its drawings 2pt into it.
        var doc = ReportDocument.Open(Fixture("GroupDrawingsGrowing.rpt"));
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        byte[] report = doc.SetObjectFormat(new(new FormatTarget("", Section: footer), [new PropertyEdit("SectionSuppress", "true")]));
        if (rule != null)
        {
            doc = ReportDocument.Open(report);
            var name = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.Binding == "customer.name");
            report = doc.SetObjectFormat(new(new FormatTarget("", name.FormatIndex!.Value), [new PropertyEdit(rule,
                Formula: rule == "CanGrow" ? "{customer.account_code} <> \"none\"" : "{customer.account_code} = \"none\"", Syntax: "Crystal")]));
        }
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, Rows([("Key", 4), ("Strategic", 3)],
            (tier, i) => $"{tier[0]}{i % 7:00}", (tier, i) => tier == "Key" && i == 3 ? "K004\r\nsecond\r\nthird" : $"{tier[0]}{i + 1:000}"))).Pdf);
        var page = Assert.Single(pdf.GetPages());
        double third = page.Height - page.GetWords().Single(w => w.Text == "third").BoundingBox.Bottom;
        var guide = page.Paths.Where(p => p.IsStroked).Select(p => p.GetBoundingRectangle()!.Value).Where(b => b.Width < .1 && Math.Abs(b.Left - 72.5) < .1)
            .Select(b => (Top: page.Height - b.Top, Bottom: page.Height - b.Bottom)).OrderBy(b => b.Top).ToArray();
        Assert.Equal(2, guide.Length);
        Assert.InRange(guide[0].Bottom, third, third + 6);
        Assert.Equal(guide[1].Top - 2, guide[0].Bottom, .2);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(3, null)]
    [InlineData(0, "if {customer.tier} = \"Key\" then color(239, 250, 240) else color(239, 250, 241)")]
    public async Task DrawingsPrintOverTheFillOfAFooterAndEndInIt(int growingText, string? formula)
    {
        // SP40 paints a page's section fills before its boxes and lines (PrintPaintOrder), so the
        // 9pt of each frame that lie in the filled footer show. The fill does not change where they end.
        var doc = ReportDocument.Open(FullFooter("FullFooterCounter", growingText));
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        byte[] report = doc.SetObjectFormat(new(new FormatTarget("", Section: footer), [new PropertyEdit("SectionBackColor", "#EFFAF0", Formula: formula)]));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, PvCountRows())).Pdf);
        var page = Assert.Single(pdf.GetPages());
        // A text of 8 lines grows the footer by 81pt, as in the next test.
        double grown = growingText == 0 ? 0 : 81;
        AssertPieces(page, (84.1, 190.1), (198.1 + grown, 376.1 + grown));
        var paths = page.Paths.ToList();
        int lastFill = paths.FindLastIndex(p => p.IsFilled && p.FillColor != null && p.FillColor.ToRGBValues() is var (r, g, _) && Math.Round((double)r * 255) == 0xEF && Math.Round((double)g * 255) == 0xFA);
        int firstDrawing = paths.FindIndex(p => p.IsStroked);
        Assert.True(lastFill >= 0 && firstDrawing > lastFill, $"fill {lastFill}, drawing {firstDrawing}");
    }

    [Fact]
    public async Task AFooterInWhichEveryCellPrintsAndOneCanGrowEndsTheDrawings()
    {
        // FullFooterCounter with the text under the fourth column made long and set to Can Grow,
        // printed with PVCount's rows (probe P-growfoot of the review of 7c674a5,
        // range-diff-and-print-regression/synth). The drawings end at their stored distance below
        // the footer's printed top, as SP40 ends them in the fixed footer (review of a8a7a1f,
        // fixes-vs-sap/sap/FullFooterCounter: 84.1-190.1 and 198.1-376.1). The long text prints on
        // 8 lines of 12pt from the top of the 15pt footer, which grows by 81pt, so the second group
        // prints that much lower. That SP40 does the same in a footer that grows is an inference:
        // no SP40 print of one is on disk.
        var printed = await PrintedReport.RenderAsync(FullFooter("FullFooterCounter", growingText: 3), PvCountRows());
        Assert.DoesNotContain(printed.Warnings, w => w.StartsWith("Print variables", StringComparison.Ordinal));
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertPieces(page, (84.1, 190.1), (279.1, 457.1));
        Assert.Equal(["1.00", "2.00"], Counters(page));
    }

    [Fact]
    public async Task AGrowingFooterOfPrintingCellsEndsDrawingsThatCrossPages()
    {
        // Span3's rows: the pieces SP40 draws to the fixed footer (FullFooterCounterSpan), with
        // the second group on page 3 lower by the first footer's growth.
        var printed = await PrintedReport.RenderAsync(FullFooter("FullFooterCounter", growingText: 3), Rows(("Key", 130), ("Strategic", 3)));
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        AssertPieces(pdf.GetPage(3), (52.1, 229.1), (318.1, 376.1));
    }

    [Theory]
    [InlineData("if {customer.tier} = \"Key\" then crSilver else crYellow")]
    [InlineData("if GroupNumber mod 2 = 0 then crSilver else crYellow")]
    public async Task AGrowingFooterWithAColourFormulaInEveryObjectEndsTheDrawings(string growing)
    {
        // The growing text has a colour that reads a field or runs at print time. The other objects have
        // one that runs at print time.
        byte[] bytes = FullFooter("FullFooterCounter", growingText: 3);
        int footer = ReportDocument.Open(bytes).Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        foreach (var name in ReportDocument.Open(bytes).Layout.Sections[footer].Objects.Select(o => o.Name).ToArray())
        {
            var doc = ReportDocument.Open(bytes);
            bytes = doc.SetObjectFormat(new(new FormatTarget("", doc.Layout.Sections[footer].Objects.Single(o => o.Name == name).FormatIndex!.Value),
                [new PropertyEdit("BackColor", Formula: name == "FootText3" ? growing
                    : "if GroupNumber mod 2 = 0 then crSilver else crYellow", Syntax: "Crystal")]));
        }
        var printed = await PrintedReport.RenderAsync(bytes, PvCountRows());
        // The print refuses a print-time formula on a text that can grow. It says so and leaves the counter out.
        bool refused = growing.Contains("GroupNumber");
        Assert.Equal(refused, printed.Warnings.Any(w => w.StartsWith("Print variables: @FootText3.BackColor", StringComparison.Ordinal)));
        Assert.Equal(refused ? 1 : 0, printed.Warnings.Count);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertPieces(page, (84.1, 190.1), (279.1, 457.1));
        Assert.Equal(refused ? [] : ["1.00", "2.00"], Counters(page));
    }

    [Theory]
    [InlineData("8", null)]
    [InlineData("6", "crBottomAligned")]
    [InlineData("6", "WhilePrintingRecords; NumberVar seen; seen := seen + 1; crBottomAligned")]
    public async Task AlignedTextsInAGrowingFooterStayInTheirObjectsAndTheDrawingsEnd(string value, string? formula)
    {
        // The footer grows by its long text. A text beside it does not grow, so its lower edge is the
        // one of its own object and not the one of the row. The drawings end where they do without
        // an alignment (AFooterInWhichEveryCellPrintsAndOneCanGrowEndsTheDrawings).
        byte[] bytes = FullFooter("FullFooterCounter", growingText: 3);
        PropertyEdit alignment = formula == null ? new("VerticalAlignment", value) : new("VerticalAlignment", value, formula, "Crystal");
        // A small font leaves room for the line to move. The long text keeps its font, and with it the height of the footer.
        Format("FootText4", new PropertyEdit("FontSize", "6"));
        Format("FootText5", new PropertyEdit("FontSize", "6"), alignment);
        // A formula that runs while records are printed needs an object of a fixed size.
        if (formula?.StartsWith("WhilePrintingRecords", StringComparison.Ordinal) != true) Format("FootText3", alignment);
        var printed = await PrintedReport.RenderAsync(bytes, PvCountRows());
        Assert.True(printed.Warnings.Count == 0, string.Join("\n", printed.Warnings));
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertPieces(page, (84.1, 190.1), (279.1, 457.1));
        Assert.Equal(["1.00", "2.00"], Counters(page));
        double[] Baselines(string text) => page.GetWords().Where(w => w.Text == text).Select(w => w.Letters[0].StartBaseLine.Y).Order().ToArray();
        double[] aligned = Baselines("Foot5"), beside = Baselines("Foot4");
        Assert.Equal(2, aligned.Length);
        Assert.Equal(2, beside.Length);
        // A line of 6 points in an object of 12 points moves down by about 5 points, and the footer grows by 81.
        for (int i = 0; i < 2; i++) Assert.InRange(beside[i] - aligned[i], 4, 6.5);

        void Format(string name, params PropertyEdit[] edits)
        {
            var doc = ReportDocument.Open(bytes);
            var target = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
            bytes = doc.SetObjectFormat(new(new FormatTarget("", target.FormatIndex!.Value), edits));
        }
    }

    [Theory]
    [InlineData(240)]
    [InlineData(200)]
    public async Task AnEmptyFooterCellWithAPrintTimeColourKeepsThePrintTimeValues(int height)
    {
        // SP40 case SpanFooterShadeCounter-groupnumber__three (review of a8a7a1f,
        // print-regression/synth/sap): GroupDrawingsSpan.rpt with GroupSum1 replaced by an empty
        // text object under the first column, whose colour the formula
        // "if GroupNumber mod 2 = 0 then crSilver else crYellow" sets, and the counter of
        // PVCount under the second, printed with Span3's rows. SAP prints 1.00 and 2.00 in the
        // footers on page 3, fills the empty object yellow (x 36, y 220.1) and then silver
        // (y 286.1), and draws Span3's pieces. The measured object is 240 twips high
        // in a 300-twip row. The shorter object checks that the height follows the design.
        // The counter alignment still differs. SP40 right-aligns the value.
        var doc = ReportDocument.Open(Fixture("GroupDrawingsSpan.rpt"));
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        byte[] bytes = doc.DeleteControl(doc.Layout.Sections[footer].Objects.Single(o => o.Name == "GroupSum1").Id);
        bytes = Shade(bytes, "", footer, new(0, 0, 1800, height), "if GroupNumber mod 2 = 0 then crSilver else crYellow");
        bytes = Counter(bytes, "", footer, new(1800, 0, 1000, 240));
        var printed = await PrintedReport.RenderAsync(bytes, Rows(("Key", 130), ("Strategic", 3)));
        Assert.DoesNotContain(printed.Warnings, w => w.StartsWith("Print variables", StringComparison.Ordinal));
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        AssertPieces(pdf.GetPage(3), (52.1, 229.1), (237.1, 295.1));
        Assert.Equal(["1.00", "2.00"], Counters(pdf.GetPage(3)));
        Assert.Empty(Counters(pdf.GetPage(1)).Concat(Counters(pdf.GetPage(2))));
        Assert.Equal(["yellow at 36, 220.1", "silver at 36, 286.1"], Shades(pdf.GetPage(3)));
        AssertShadeSize(pdf.GetPage(3), 90, height / 20d);
        Assert.Empty(Shades(pdf.GetPage(1)).Concat(Shades(pdf.GetPage(2))));
    }

    [Fact]
    public async Task AnEmptyFooterCellWithAPrintTimeColourInASubreportKeepsThePrintTimeValues()
    {
        // The case above inside an embedded subreport (probe F-sub-groupnumber-counter__subsmall of
        // the review of 7c674a5, range-diff-and-print-regression/synth): GroupDrawingsSubreport.rpt
        // with the child's GroupSum1 replaced by the same empty text object and counter, printed
        // with one parent row and the child rows Key 5 and Strategic 3, on one page. Not measured
        // in SP40. Main 88656d1 prints the values, fills and warnings as here (base-vs-head.txt of
        // verify-range-diff-and-print-regression-1); the drawings reach the footers, as #136
        // prints them in an embedded placement on one page.
        static string Child(byte[] bytes) => Assert.Single(ReportDocument.Open(bytes).Layout.Subreports).Id;
        byte[] bytes = Fixture("GroupDrawingsSubreport.rpt");
        var child = Assert.Single(ReportDocument.Open(bytes).Layout.Subreports);
        int footer = child.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        bytes = ReportDocument.Open(bytes).DeleteControl(child.Layout.Sections[footer].Objects.Single(o => o.Name == "GroupSum1").Id);
        bytes = Shade(bytes, Child(bytes), footer, new(0, 0, 1800, 240), "if GroupNumber mod 2 = 0 then crSilver else crYellow");
        bytes = Counter(bytes, Child(bytes), footer, new(1800, 0, 1000, 240));
        var printed = await PrintedReport.RenderAsync(bytes, SubreportRows([("Key", 5), ("Strategic", 3)]));
        Assert.DoesNotContain(printed.Warnings, w => w.StartsWith("Print variables", StringComparison.Ordinal));
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertPieces(page, (144.1, 226.1), (234.1, 292.1));
        Assert.Equal(["1.00", "2.00"], Counters(page));
        Assert.Equal(["yellow at 36, 217.1", "silver at 36, 283.1"], Shades(page));
    }

    [Fact]
    public async Task AnEmptyRepeatedHeaderCellWithAPrintTimeColourKeepsThePrintTimeValues()
    {
        // SP40 case RepeatHeaderShadeCounter-printvar2__three (review of a8a7a1f,
        // print-regression/synth/sap): OuterGridRepeat (GroupDrawingsNestedRepeatOuter.rpt
        // without the shapes of its repeated outer header, a row of cells) with an empty text
        // object under the second column, whose colour a WhilePrintingRecords formula
        // alternates, and the counter of PVCount under the third. SAP repeats the header on
        // pages 2 and 3: it prints 1.00, 2.00, 3.00 and 4.00 in the copies, fills them yellow,
        // silver, yellow and silver, and draws OuterGridRepeat's inner pieces.
        // The counter alignment still differs, as in the footer case above.
        var doc = ReportDocument.Open(Fixture("GroupDrawingsNestedRepeatOuter.rpt"));
        int outer = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group header", StringComparison.Ordinal));
        byte[] bytes = WithoutShapes(Fixture("GroupDrawingsNestedRepeatOuter.rpt"), outer);
        bytes = Shade(bytes, "", outer, new(1800, 0, 1000, 240),
            "WhilePrintingRecords;\r\nNumberVar shade;\r\nshade := shade + 1;\r\nif shade mod 2 = 0 then crSilver else crYellow");
        bytes = Counter(bytes, "", outer, new(2800, 0, 900, 240));
        var printed = await PrintedReport.RenderAsync(bytes, NestedRows());
        Assert.DoesNotContain(printed.Warnings, w => w.StartsWith("Print variables", StringComparison.Ordinal));
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        (double, double)[][] inner =
            [[(99.1, 718.6), (724.1, 775)], [(67.1, 640.1), (645.6, 775)], [(67.1, 328.1), (363.6, 419.1)]];
        string[][] counters = [["1.00"], ["2.00"], ["3.00", "4.00"]];
        string[][] shades =
            [["yellow at 126, 82.1"], ["silver at 126, 52.1"], ["yellow at 126, 52.1", "silver at 126, 346.6"]];
        foreach (var page in pdf.GetPages())
        {
            AssertLine(page, InnerGuide, 288, inner[page.Number - 1]);
            AssertBox(page, InnerFrame, 306, inner[page.Number - 1]);
            Assert.Equal(counters[page.Number - 1], Counters(page));
            Assert.Equal(shades[page.Number - 1], Shades(page));
            AssertShadeSize(page, 50, 12);
        }
    }

    [Fact]
    public async Task ARepeatedHeaderInASectionWithABackgroundColourStillStartsTheInnerPieces()
    {
        // OuterGridRepeat with a fixed background colour on its repeated outer header. The
        // converter gives every empty cell of a coloured section a style that holds the
        // colour, and an empty cell stays a place to mark where the header prints. SAP never
        // printed this colour; it moves nothing, so the inner pieces are expected where SAP
        // draws them in OuterGridRepeat (review of 2a92ebf, range-diff-correctness/sap-probes).
        var doc = ReportDocument.Open(Fixture("GroupDrawingsNestedRepeatOuter.rpt"));
        int outer = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group header", StringComparison.Ordinal));
        byte[] bytes = WithoutShapes(Fixture("GroupDrawingsNestedRepeatOuter.rpt"), outer);
        bytes = ReportDocument.Open(bytes).SetObjectFormat(new(new FormatTarget("", Section: outer), [new PropertyEdit("SectionBackColor", "#E0E0E0")]));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(bytes, NestedRows())).Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        (double, double)[][] inner =
            [[(99.1, 718.6), (724.1, 775)], [(67.1, 640.1), (645.6, 775)], [(67.1, 328.1), (363.6, 419.1)]];
        foreach (var page in pdf.GetPages())
        {
            Assert.Contains(Fills(page, 0xE0E0E0), f => Near(f.Left, 36));
            AssertLine(page, InnerGuide, 288, inner[page.Number - 1]);
            AssertBox(page, InnerFrame, 306, inner[page.Number - 1]);
        }
    }

    [Fact]
    public async Task APageWithoutAFooterEndsThePiecesAtItsLastSection()
    {
        // SAP probe PageFooterSuppressed: GroupDrawingsSpan.rpt with its page footer suppressed.
        using var pdf = await Render("GroupDrawingsPageFooterSuppressed.rpt", Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 793.1));
        AssertPieces(pdf.GetPage(2), (52.1, 796.1));
        AssertPieces(pdf.GetPage(3), (52.1, 181.1), (189.1, 247.1));
    }

    [Theory]
    // SAP probe TwoPageHeaders: an empty 15pt second page header section.
    [InlineData("GroupDrawingsTwoPageHeaders.rpt", 99.1, 67.1, 280.1, 288.1, 346.1)]
    // SAP probe PHSuppressed: the page header suppressed; the body starts at the top margin.
    [InlineData("GroupDrawingsPageHeaderSuppressed.rpt", 67.1, 35.1, 188.1, 196.1, 254.1)]
    // SAP probe PHFormulaAfterFirst: the page header suppressed by formula after page 1.
    [InlineData("GroupDrawingsPageHeaderAfterFirst.rpt", 84.1, 35.1, 200.1, 208.1, 266.1)]
    public async Task EveryPageStartsItsPiecesBelowThePageHeaderSectionsPrintedOnIt(
        string fixture, double start, double bodyTop, double groupEnd, double nextStart, double nextEnd)
    {
        using var pdf = await Render(fixture, Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (start, 775));
        AssertPieces(pdf.GetPage(2), (bodyTop, 775));
        AssertPieces(pdf.GetPage(3), (bodyTop, groupEnd), (nextStart, nextEnd));
    }

    [Fact]
    public async Task APageHeaderWithoutObjectsStillMovesThePiecesBelowIt()
    {
        // SAP probe PHEmpty (review 136 at 2a92ebf, fixes-vs-sap/sap): GroupDrawingsSpan.rpt with
        // every object of its page header removed. The empty header keeps its 340 twips, so
        // the pieces lie where they lie in Span3.
        var report = ReadModel("GroupDrawingsSpan.rpt");
        report.Sections.Single(s => s.Type == SectionType.PageHeader).Objects.Clear();
        using var pdf = await Render(report, Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (84.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        AssertPieces(pdf.GetPage(3), (52.1, 229.1), (237.1, 295.1));
    }

    [Fact]
    public async Task APageHeaderThatGrowsMovesThePiecesBelowItsPrintedHeight()
    {
        // Probe P-growhead of the review of 7c674a5 (range-diff-and-print-regression/synth):
        // GroupDrawingsSpan.rpt with a long text set to Can Grow in its page header, 1100 twips
        // wide at the right, printed with 57 Key rows and 3 Strategic rows. The page header grows
        // to several lines on every page. Not SAP's output: SAP was not measured for a page header
        // that grows. As for every page header SAP printed, the pieces start below it on page 2,
        // not at the 17pt the converter gives its row. #136 prints these pieces (its head 7c674a5:
        // verify-range-diff-and-print-regression-1/head-vs-ph-unsized.txt); main before it kept the
        // Key group's drawings at their local size.
        byte[] bytes = Fixture("GroupDrawingsSpan.rpt");
        int header = ReportDocument.Open(bytes).Layout.Sections.ToList().FindIndex(s => s.Name == "Page header");
        bytes = ReportDocument.Open(bytes).InsertControl(new("", header, "Text", "PageNote", new(8100, 0, 1100, 240), LongNote));
        bytes = Grow(bytes, "", "PageNote");
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(bytes, Rows(("Key", 57), ("Strategic", 3)))).Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (163.1, 775));
        AssertPieces(pdf.GetPage(2), (131.1, 236.1), (244.1, 302.1));
        // The last line of the grown page header ends just above the first piece of page 2.
        var last = Assert.Single(pdf.GetPage(2).GetWords(), w => w.Text == "grow");
        Assert.InRange(pdf.GetPage(2).Height - last.BoundingBox.Bottom, 100, 131.1);
    }

    [Fact]
    public async Task ASecondPageHeaderSectionSuppressedOnEvenPagesMovesThePiecesOnOddPagesOnly()
    {
        // SAP probe PH2SuppEven (review 136 at 2a92ebf, fixes-vs-sap/sap): GroupDrawingsTwoPageHeaders.rpt
        // with its empty second page header section suppressed by the formula
        // PageNumber mod 2 = 0. Pages 1 and 3 print both sections, page 2 only the first.
        var report = ReadModel("GroupDrawingsTwoPageHeaders.rpt");
        int second = report.Sections.FindLastIndex(s => s.Type == SectionType.PageHeader);
        var section = report.Sections[second];
        report.Sections[second] = new Section
        {
            Type = section.Type, GroupLevel = section.GroupLevel, HeightTwips = section.HeightTwips,
            Objects = section.Objects, SuppressFormula = "PageNumber mod 2 = 0"
        };
        using var pdf = await Render(report, Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        AssertPieces(pdf.GetPage(1), (99.1, 775));
        AssertPieces(pdf.GetPage(2), (52.1, 775));
        AssertPieces(pdf.GetPage(3), (67.1, 256.1), (264.1, 322.1));
    }

    [Fact]
    public async Task ADropShadowFollowsEveryPieceOfItsBox()
    {
        // SAP probe Shadow: GroupFrame and OpenFrame of GroupDrawingsSpan.rpt cast a drop
        // shadow, which SAP fills in each box's line colour from every piece, 3pt right and
        // down, where the box does not cover it.
        using var pdf = await Render("GroupDrawingsShadow.rpt", Rows(("Key", 130), ("Strategic", 3)));
        Assert.Equal(3, pdf.NumberOfPages);
        (double, double)[][] pieces = [[(84.1, 775)], [(52.1, 775)], [(52.1, 229.1), (237.1, 295.1)]];
        foreach (var page in pdf.GetPages())
        {
            AssertPieces(page, pieces[page.Number - 1]);
            foreach (var (rgb, left) in Frames.Take(2))
            {
                var fills = Fills(page, rgb);
                Assert.Equal(pieces[page.Number - 1].Length * 2, fills.Length);
                foreach (var (top, bottom) in pieces[page.Number - 1])
                {
                    Assert.Contains(fills, f => Near(f.Left, left + 24) && Near(f.Right, left + 27) && Near(f.Top, top + 3) && Near(f.Bottom, bottom + 3));
                    Assert.Contains(fills, f => Near(f.Left, left + 3) && Near(f.Right, left + 27) && Near(f.Top, bottom) && Near(f.Bottom, bottom + 3));
                }
            }
            // The converter's black strips at the box's local size are gone.
            Assert.DoesNotContain(Fills(page, 0x000000), f => f.Left < 300);
        }
    }

    [Theory]
    // The layouts that only this print extends, each with a guide's kind word set to 1, as the
    // guide of GroupDrawings.rpt has it. The guide is then a line whose tail names its group footer
    // but which SP40 prints with no length (#141's reading of word 1, backlog R-045 (a)). No SP40
    // evidence on disk has such a line in these layouts, so the expected value of the guide is
    // main's print: main 88656d1 run on the same input (evidence/R-006/round6/noguide-main-pre.txt,
    // and noguide-v2-main-pre.txt for nested) prints it at its local 7pt wherever its header
    // prints, also in the groups that start and end on one page. The patch changes nothing but the
    // kind words of the named guides. The other drawings are expected where SP40 prints them in the
    // unpatched case whose report and rows these are:
    // - nested: SAP case Nested (evidence/R-006/sap/Nested), SpanGuide and InnerGuide patched; the
    //   outer group Strategic (page 3) and the inner groups K1 (page 1) and S1 (page 3) start and end
    //   on one page.
    // - cells: SP40 probe FullFooterCounter (evidence/review-136-a8a7a1f/fixes-vs-sap/sap/FullFooterCounter),
    //   a footer with an object below each column of Details, SpanGuide patched; both groups print on one page.
    // - twocol: SP40 probe TwoColumnTotal (evidence/review-136-a8a7a1f/fixes-vs-sap/sap/TwoColumnTotal),
    //   the same with two columns, SpanGuide patched; both groups print on one page. Main 989610c printed
    //   these two footers as cells and the guide at 7pt. A footer prints as one band now, and SP40 prints
    //   the guide of such a footer with no length.
    // - repeat: SAP case RepeatHeader (evidence/R-006/sap/RepeatHeader), SpanGuide patched; Strategic
    //   starts and ends on page 3.
    // - extend: SAP case Extend (evidence/R-006/sap/Extend), SpanGuide (Extend to Bottom of Section)
    //   patched; Strategic starts and ends on page 3.
    [InlineData("nested")]
    [InlineData("cells")]
    [InlineData("twocol")]
    [InlineData("repeat")]
    [InlineData("extend")]
    public async Task AGuideSapPrintsWithNoLengthKeepsMainsSizeInEveryLayoutOnlyThisPrintExtends(string layout)
    {
        var (report, rows) = NoLengthGuide(layout);
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, rows)).Pdf);
        // Main's print of the patched guide per page, and SP40's pieces of the boxes beside it.
        (double, double)[][] guide, boxes;
        switch (layout)
        {
            case "nested":
                guide = [[(99.1, 106.1), (724.1, 731.1)], [(630.6, 637.6)], [(324.6, 331.6)]];
                boxes = [[(99.1, 718.6), (724.1, 775)], [(52.1, 625.1), (630.6, 775)], [(52.1, 289.1), (324.6, 380.1)]];
                break;
            case "cells":
            case "twocol":
                guide = [[(84.1, 84.1), (198.1, 198.1)]];
                boxes = [[(84.1, 190.1), (198.1, 376.1)]];
                break;
            case "repeat":
                guide = [[(84.1, 91.1)], [(54.1, 61.1)], [(54.1, 61.1), (276.1, 283.1)]];
                boxes = [[(84.1, 775)], [(54.1, 775)], [(54.1, 268.1), (276.1, 334.1)]];
                break;
            default:
                guide = [[(84.1, 91.1)], [], [(237.1, 244.1)]];
                boxes = [[(84.1, 775)], [(52.1, 775)], [(52.1, 229.1), (237.1, 295.1)]];
                break;
        }
        Assert.Equal(guide.Length, pdf.NumberOfPages);
        foreach (var page in pdf.GetPages())
        {
            int n = page.Number - 1;
            if (layout == "nested")
            {
                // Both guides at main's print; the inner box and the outer boxes at SAP's pieces of
                // case Nested.
                (double, double)[][] outerGuide = [[(84.1, 91.1)], [], [(309.6, 316.6)]];
                (double, double)[][] outer = [[(84.1, 775)], [(52.1, 775)], [(52.1, 301.6), (309.6, 392.6)]];
                AssertLine(page, Guide, 72, outerGuide[n]);
                AssertLine(page, InnerGuide, 288, guide[n]);
                AssertBox(page, InnerFrame, 306, boxes[n]);
                foreach (var (rgb, left) in Frames) AssertBox(page, rgb, left, outer[n]);
                continue;
            }
            AssertLine(page, Guide, 72, guide[n]);
            if (layout == "extend")
            {
                // ExtendFrame ends with the 15pt footer, GroupFrame 9pt into it (SAP case Extend).
                (double, double)[][] extended = [[(84.1, 775)], [(52.1, 775)], [(52.1, 235.1), (237.1, 301.1)]];
                AssertBox(page, 0x20A020, 126, extended[n]);
                AssertBox(page, 0x1870B8, 90, boxes[n]);
            }
            else foreach (var (rgb, left) in Frames) AssertBox(page, rgb, left, boxes[n]);
        }
    }

    [Theory]
    // The child's SpanGuide of GroupDrawingsSubreport.rpt with its kind word set to 1, in a
    // placement that Span3's child rows split over three pages (probe W-sub__subspan3 of the review
    // of 7c674a5, range-diff-and-print-regression/synth). Child rows keyed by the placement's scope
    // ("/1") make the print use a copy of the child, which must carry the guide's reading; keyed by
    // the placement's name, the print uses the child itself. No SP40 evidence on disk has such a
    // line in a subreport. Main keeps the guide at its local 7pt where each group header prints
    // and prints none of it on page 2, in both cases (main 88656d1:
    // verify-range-diff-and-print-regression-1/base-vs-head.txt). Main dbcd049 prints the same
    // guides, the one on page 3 29pt lower: #142 prints the parent's page header and footer on the
    // pages a split placement continues onto. GroupFrame runs to the end of the placement on page 1,
    // as in SAP case Subreport.
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGuideSapPrintsWithNoLengthKeepsMainsSizeInASplitSubreportPlacement(bool scoped)
    {
        byte[] report = KindWordOneIn(Fixture("GroupDrawingsSubreport.rpt"), "Subdocument 1", "SpanGuide");
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, SubreportRows([("Key", 130), ("Strategic", 3)], scoped))).Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        AssertLine(pdf.GetPage(1), Guide, 72, (144.1, 151.1));
        Assert.Empty(Sides(pdf.GetPage(2), Guide));
        AssertLine(pdf.GetPage(3), Guide, 72, (297.1, 304.1));
        AssertBox(pdf.GetPage(1), Frames[0].Rgb, Frames[0].Left, (144.1, 769.1));
    }

    private static (double Left, double Right, double Top, double Bottom)[] Fills(Page page, int rgb) => page.Paths
        .Where(p => p.IsFilled && p.FillColor != null && ColorMatches(p.FillColor.ToRGBValues(), rgb))
        .Select(p => p.GetBoundingRectangle()!.Value)
        .Select(r => (r.Left, r.Right, page.Height - r.Top, page.Height - r.Bottom)).ToArray();

    private static void AssertPieces(Page page, params (double Top, double Bottom)[] pieces)
    {
        AssertLine(page, Guide, 72, pieces);
        foreach (var (rgb, left) in Frames) AssertBox(page, rgb, left, pieces);
    }

    private static void AssertLine(Page page, int rgb, double x, params (double Top, double Bottom)[] pieces)
    {
        double strokeX = x + 0.5;
        var lines = Sides(page, rgb).OrderBy(l => l.Top).ToArray();
        Assert.Equal(pieces.Length, lines.Length);
        foreach (var (line, piece) in lines.Zip(pieces))
            Assert.True(Near(line.Left, strokeX) && Near(line.Right, strokeX) && Near(line.Top, piece.Top) && Near(line.Bottom, piece.Bottom),
                $"Page {page.Number}: line {line} instead of x {strokeX}, {piece}.");
    }

    // Every piece is a closed box stroked 0.5pt inside its bounds: two sides and both edges.
    private static void AssertBox(Page page, int rgb, double left, params (double Top, double Bottom)[] pieces)
    {
        const double width = 24, inset = 0.5;
        var sides = Sides(page, rgb);
        Assert.Equal(pieces.Length * 4, sides.Length);
        double strokeLeft = left + inset, strokeRight = left + width - inset;
        foreach (var (top, bottom) in pieces)
        {
            double strokeTop = top + inset, strokeBottom = bottom - inset;
            foreach (double x in new[] { strokeLeft, strokeRight })
                Assert.Contains(sides, s => Near(s.Left, x) && Near(s.Right, x) && Near(s.Top, strokeTop) && Near(s.Bottom, strokeBottom));
            foreach (double y in new[] { strokeTop, strokeBottom })
                Assert.Contains(sides, s => Near(s.Left, strokeLeft) && Near(s.Right, strokeRight) && Near(s.Top, y) && Near(s.Bottom, y));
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

    private static JsonElement Rows((string Tier, int Count)[] groups, Func<string, int, string> code,
        Func<string, int, string>? name = null) =>
        JsonSerializer.SerializeToElement(groups.SelectMany(g => Enumerable.Range(0, g.Count).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = name?.Invoke(g.Tier, i) ?? $"{g.Tier[0]}{i + 1:000}",
            ["customer.account_code"] = code(g.Tier, i),
            ["customer.tier"] = g.Tier,
            ["customer.credit_limit"] = 10 + i,
        })));

    // The invented rows of the nested SAP runs: Key's inner groups K1, K2 and K3 of 50, 50 and
    // 30 rows, and Strategic's S1 of 3 rows.
    private static JsonElement NestedRows() => Rows([("Key", 130), ("Strategic", 3)],
        (tier, i) => tier == "Key" ? (i < 50 ? "K1" : i < 100 ? "K2" : "K3") : "S1");

    // The rows of the narrow SP40 probes: one parent row and the child's invented rows, keyed by
    // the placement's name or by its scope.
    private static JsonElement SubreportRows((string Tier, int Count)[] groups, bool scoped = false, int parents = 1) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = Enumerable.Range(1, parents).Select(i => new Dictionary<string, object>
            {
                ["customer.name"] = $"Parent{i}", ["customer.account_code"] = "P01", ["customer.tier"] = "Key", ["customer.credit_limit"] = i,
            }),
            ["subreports"] = new Dictionary<string, JsonElement> { [scoped ? "/1" : "GroupChild"] = Rows(groups) },
            ["reportDate"] = "2026-12-08",
            ["reportTime"] = "09:41:00",
        });

    // GroupDrawingsSubreport.rpt as in the narrow SP40 probes: the placement 1700 twips wide and
    // the footer sum 1600 twips wide, or a field of a print-time formula in place of the sum.
    private static byte[] NarrowSubreport(string? footerFormula = null, int fieldWidth = 1600, int placementWidth = 1700)
    {
        var doc = ReportDocument.Open(Fixture("GroupDrawingsSubreport.rpt"));
        var placement = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupChild");
        var child = Assert.Single(doc.Layout.Subreports);
        int footer = child.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        var sum = child.Layout.Sections[footer].Objects.Single(o => o.Name == "GroupSum1");
        byte[] bytes = doc.SaveDesign(new DesignChanges
        {
            Bounds = { [placement.Id] = placement.Bounds with { Width = placementWidth }, [sum.Id] = sum.Bounds with { Width = fieldWidth } },
        });
        if (footerFormula is null) return bytes;
        doc = ReportDocument.Open(bytes);
        child = Assert.Single(doc.Layout.Subreports);
        bytes = doc.DeleteControl(child.Layout.Sections[footer].Objects.Single(o => o.Name == "GroupSum1").Id);
        bytes = ReportDocument.Open(bytes).SetScript(new(child.Id, "GroupCount", "Crystal", "Number", footerFormula));
        return ReportDocument.Open(bytes).InsertControl(new(child.Id, footer, "Field", "GroupCountField", new(0, 0, fieldWidth, 240))
            { BindingKind = "Formula", Binding = "@GroupCount" });
    }

    // The 1600-twip field ends at x 116 pt. The child frame ends at 121 pt and
    // the generated column at 126 pt. The values must fit inside the field.
    private static string[] FooterValues(Page page, double right = 116)
    {
        var totals = page.GetWords().Where(w => w.BoundingBox.Left > 35 && w.BoundingBox.Left < 121 &&
            Regex.IsMatch(w.Text, @"^[\d,]+\.\d\d$")).OrderByDescending(w => w.BoundingBox.Bottom).ToArray();
        Assert.All(totals, w => Assert.InRange(w.BoundingBox.Right, right - 1, right + 0.5));
        return totals.Select(w => w.Text).ToArray();
    }

    private const int Yellow = 0xFFFF00, Silver = 0xC0C0C0;
    private const string PvCounter = "WhilePrintingRecords;\r\nNumberVar pvCounter;\r\npvCounter := pvCounter + 1;\r\npvCounter";

    // The rows of SP40 probe PVCount and its relatives: Alpha (Strategic, 100), Birch (Key, 50)
    // and Cedar (Strategic, -25) in turn, 20 rows.
    private static JsonElement PvCountRows() =>
        JsonSerializer.SerializeToElement(Enumerable.Range(0, 20).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = new[] { "Alpha", "Birch", "Cedar" }[i % 3],
            ["customer.account_code"] = new[] { "A01", "B02", "C03" }[i % 3],
            ["customer.tier"] = new[] { "Strategic", "Key", "Strategic" }[i % 3],
            ["customer.credit_limit"] = new[] { 100, 50, -25 }[i % 3],
        }));

    private const string LongNote = "A long note that wraps over several lines in this narrow cell and makes the row grow";

    // The footers of SP40 probes FullFooterCounter and TwoColumnTotal (review of a8a7a1f,
    // fixes-vs-sap), written with the same edits as there. With growingText, the text under that
    // column of FullFooterCounter is LongNote and can grow.
    private static byte[] FullFooter(string probe, int growingText = 0)
    {
        byte[] bytes = Fixture("GroupDrawingsSpan.rpt");
        string[] gone = probe == "TwoColumnTotal"
            ? ["DetAccount", "DetTier", "DetBasicHello", "DetBasicTierLabel", "DetBasicCreditBand", "DetBasicDoubleFn", "GroupSum1"]
            : ["GroupSum1"];
        foreach (var name in gone)
        {
            var doc = ReportDocument.Open(bytes);
            bytes = doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).Id);
        }
        int footer = ReportDocument.Open(bytes).Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        if (probe == "TwoColumnTotal")
        {
            var doc = ReportDocument.Open(bytes);
            var credit = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetCreditLimit");
            bytes = doc.SaveDesign(new DesignChanges { Bounds = { [credit.Id] = new(1800, 20, 1100, 200) } });
            bytes = ReportDocument.Open(bytes).InsertControl(new("", footer, "Text", "TotalLabel", new(0, 0, 1800, 240), "Group number"));
            return Counter(bytes, "", footer, new(1800, 0, 1100, 240));
        }
        bytes = Counter(bytes, "", footer, new(0, 0, 1800, 240));
        (int Left, int Width)[] columns = [(1800, 1000), (2800, 900), (3700, 1100), (4800, 1900), (6700, 1400), (8100, 1100), (9200, 1267)];
        foreach (var (column, n) in columns.Select((c, i) => (c, i + 1)))
            bytes = ReportDocument.Open(bytes).InsertControl(new("", footer, "Text", $"FootText{n}", new(column.Left, 0, column.Width, 240),
                n == growingText ? LongNote : $"Foot{n}"));
        return growingText > 0 ? Grow(bytes, "", $"FootText{growingText}") : bytes;
    }

    // FullFooterCounter's footer with an invented 8x8 grey picture under the first column, the
    // counter under the second and the texts Foot2 to Foot7 under the other six, as in probe
    // PicFirst of the review of 7c674a5 (fixes-vs-sap/pic).
    private static byte[] PictureFirstFooter()
    {
        var doc = ReportDocument.Open(Fixture("GroupDrawingsSpan.rpt"));
        byte[] bytes = doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupSum1").Id);
        int footer = ReportDocument.Open(bytes).Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(new SKColor(0x80, 0x80, 0x80));
        using var image = SKImage.FromBitmap(bitmap);
        using var picture = image.Encode(SKEncodedImageFormat.Png, 100);
        bytes = ReportDocument.Open(bytes).InsertControl(new("", footer, "Picture", "FootPicture", new(0, 0, 1800, 240)) { Image = picture.ToArray() });
        bytes = Counter(bytes, "", footer, new(1800, 0, 1000, 240));
        (int Left, int Width)[] columns = [(2800, 900), (3700, 1100), (4800, 1900), (6700, 1400), (8100, 1100), (9200, 1267)];
        foreach (var (column, n) in columns.Select((c, i) => (c, i + 2)))
            bytes = ReportDocument.Open(bytes).InsertControl(new("", footer, "Text", $"FootText{n}", new(column.Left, 0, column.Width, 240), $"Foot{n}"));
        return bytes;
    }

    // The report with the named object set to Can Grow.
    private static byte[] Grow(byte[] bytes, string scope, string name)
    {
        var doc = ReportDocument.Open(bytes);
        var obj = ScopeLayout(doc, scope).Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
        return doc.SetObjectFormat(new(new FormatTarget(scope, obj.FormatIndex!.Value), [new PropertyEdit("CanGrow", "true")]));
    }

    private static ReportLayout ScopeLayout(ReportDocument doc, string scope) =>
        scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout;

    // PVCount's print-time counter, @GroupCount, in a field at the given place.
    private static byte[] Counter(byte[] bytes, string scope, int section, ObjectBounds bounds)
    {
        bytes = ReportDocument.Open(bytes).SetScript(new(scope, "GroupCount", "Crystal", "Number", PvCounter));
        return ReportDocument.Open(bytes).InsertControl(new(scope, section, "Field", "GroupCountField", bounds)
            { BindingKind = "Formula", Binding = "@GroupCount" });
    }

    // An empty text object whose background colour the formula sets, as in the shade cases of
    // the review of a8a7a1f (print-regression/gen).
    private static byte[] Shade(byte[] bytes, string scope, int section, ObjectBounds bounds, string formula)
    {
        bytes = ReportDocument.Open(bytes).InsertControl(new(scope, section, "Text", "ShadeText", bounds, ""));
        var doc = ReportDocument.Open(bytes);
        var shade = ScopeLayout(doc, scope).Sections[section].Objects.Single(o => o.Name == "ShadeText");
        return doc.SetObjectFormat(new(new FormatTarget(scope, shade.FormatIndex!.Value),
            [new PropertyEdit("BackColor", "#FFFFCC", Formula: formula, Syntax: "Crystal")]));
    }

    private static byte[] WithoutShapes(byte[] bytes, int section)
    {
        foreach (var name in ReportDocument.Open(bytes).Layout.Sections[section].Objects.Where(o => o.Kind is "Line" or "Box").Select(o => o.Name).ToArray())
        {
            var doc = ReportDocument.Open(bytes);
            bytes = doc.DeleteControl(doc.Layout.Sections[section].Objects.Single(o => o.Name == name).Id);
        }
        return bytes;
    }

    // The counter values a page prints left of the inner drawings, top to bottom.
    private static string[] Counters(Page page) => page.GetWords()
        .Where(w => w.BoundingBox.Left < 280 && Regex.IsMatch(w.Text, @"^\d\.00$"))
        .OrderByDescending(w => w.BoundingBox.Bottom).Select(w => w.Text).ToArray();

    // The yellow and silver fills of a page, top to bottom, with their left and top.
    private static string[] Shades(Page page) =>
        Fills(page, Yellow).Select(f => (Name: "yellow", f.Left, f.Top)).Concat(Fills(page, Silver).Select(f => (Name: "silver", f.Left, f.Top)))
            .OrderBy(f => f.Top).Select(f => FormattableString.Invariant($"{f.Name} at {f.Left:0.#}, {f.Top:0.0}")).ToArray();

    private static void AssertShadeSize(Page page, double width, double height)
    {
        foreach (var fill in Fills(page, Yellow).Concat(Fills(page, Silver)))
        {
            Assert.Equal(width, fill.Right - fill.Left, 2);
            Assert.Equal(height, fill.Bottom - fill.Top, 2);
        }
    }

    // The report and rows of each layout of the no-length guide test, with the guide's kind word set to 1.
    private static (byte[] Report, JsonElement Rows) NoLengthGuide(string layout) => layout switch
    {
        "nested" => (KindWordOne(Fixture("GroupDrawingsNested.rpt"), "SpanGuide", "InnerGuide"), NestedRows()),
        "cells" => (KindWordOne(FullFooter("FullFooterCounter"), "SpanGuide"), PvCountRows()),
        "twocol" => (KindWordOne(FullFooter("TwoColumnTotal"), "SpanGuide"), PvCountRows()),
        "repeat" => (KindWordOne(Fixture("GroupDrawingsRepeat.rpt"), "SpanGuide"), Rows(("Key", 130), ("Strategic", 3))),
        "extend" => (KindWordOne(Fixture("GroupDrawingsExtend.rpt"), "SpanGuide"), Rows(("Key", 130), ("Strategic", 3))),
        _ => throw new ArgumentOutOfRangeException(nameof(layout)),
    };

    // The report with the kind word after each named line's drawing record set to 1 (horizontal).
    // Every other byte of the decoded contents stays as it was.
    private static byte[] KindWordOne(byte[] bytes, params string[] names) => KindWordOneIn(bytes, "", names);

    // As above, for the lines of the report in the named storage ("" for the main report).
    private static byte[] KindWordOneIn(byte[] bytes, string storage, params string[] names) =>
        ReplaceContents(bytes, storage, contents =>
        {
            var payload = ContentsCodec.Decode(contents);
            foreach (var name in names)
            {
                var wrapper = TslvReader.ReadAll(payload).Single(r => r.Tag == 170
                    && r.ParseChildren()[0].ParseChildren()[0].ReadMutf8String(16, out _) == name);
                var geometry = NativeShapeGeometry.Read(wrapper)!;
                Assert.Equal(0, geometry.Word);
                geometry.WriteKind(payload, wrapper, box: false, vertical: false);
                Assert.Equal(1, NativeShapeGeometry.Read(TslvReader.ReadAll(payload).Single(r => r.StreamOffset == wrapper.StreamOffset))!.Word);
            }
            return ContentsCodec.Encode(payload, contents);
        });

    private static Section OuterHeader(ReportDefinition report) =>
        report.Sections.Single(s => s.Type == SectionType.GroupHeader && s.GroupLevel == 0);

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
