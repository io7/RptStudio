using System.Buffers.Binary;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

// SP40 marks each drawing with a word after its nested drawing record (0 for a vertical line or one
// that ends in another section, 1 for a horizontal line, FFFF for a box), keeps a vertical line's
// pattern in the left border edge, stores the distance from the top to the end bottom as the height
// of a drawing that ends in a later section (and a line's end at its left), reads a box that ends in
// its own section from its stored right and bottom, and reads a line that ends there by its kind word.
// These tests pin the records RptStudio writes to that form. The SP40 probes they name are under
// evidence/R-019/ (R-019 rounds 1 to 3), evidence/R-042/probe/ and evidence/review-141-*/ in the PM folder.
public sealed class SpanningDrawingRecordTests
{
    private const int Guide = 0xC000A0;
    private const int Frame = 0x1870B8;
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static LayoutObject Named(ReportDocument doc, string name) =>
        doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);

    [Theory]
    [InlineData("Line", 0, 200, 0x0000, "01000000")]
    [InlineData("Line", 200, 0, 0x0001, "00000100")]
    [InlineData("Box", 200, 200, 0xFFFF, "01010101")]
    public void InsertedDrawingsCarryTheKindWordAndBorderEdgeSp40Writes(string kind, int width, int height, int word, string edges)
    {
        var saved = ReportDocument.Open(Fixture("BasicSyntax.rpt")).InsertControl(new("", 0, kind, "Drawing", new(30, 30, width, height)));
        var stored = Drawing(saved, "Drawing");
        Assert.Equal((word, edges, (byte)0), (stored.Word, stored.Edges, stored.Byte24));
        Assert.Equal((width, height, 30 + width, 30 + height), (stored.Width, stored.Height, stored.Right, stored.Bottom));
        Assert.Equal(1, Named(ReportDocument.Open(saved), "Drawing").DrawingStyle!.Pattern);
    }

    // Ten drawings made in the group header (section 2) or Details (3) of GroupDrawings.rpt, some
    // ending in Details or the group footer (4), written as an editor writes them: insert, then move
    // the end. The expected values are those SP40 saves for the same drawings.
    [Theory]
    [InlineData("Line", 2, 4800, 40, 0, 160, 2, 200, 0x0000, "01000000", 160, 4800)]
    [InlineData("Line", 2, 4900, 100, 1000, 0, 2, 100, 0x0001, "00000100", 0, 5900)]
    [InlineData("Box", 2, 6000, 40, 480, 160, 2, 200, 0xFFFF, "01010101", 160, 6480)]
    [InlineData("Line", 2, 6600, 40, 0, 60, 4, 180, 0x0000, "01000000", 140, 6600)]
    [InlineData("Box", 2, 6700, 40, 480, 60, 4, 180, 0xFFFF, "01010101", 140, 7180)]
    [InlineData("Line", 2, 7300, 40, 0, 60, 3, 200, 0x0000, "01000000", 160, 7300)]
    [InlineData("Box", 2, 7400, 40, 480, 60, 3, 200, 0xFFFF, "01010101", 160, 7880)]
    [InlineData("Line", 2, 8000, 200, 0, 60, 4, 100, 0x0000, "01000000", 100, 8000)]
    [InlineData("Box", 2, 8100, 200, 480, 60, 4, 100, 0xFFFF, "01010101", 100, 8580)]
    [InlineData("Line", 3, 8700, 20, 0, 60, 4, 180, 0x0000, "01000000", 160, 8700)]
    public void EachComparedDrawingIsStoredAsSp40SavesIt(string kind, int section, int left, int top, int width, int height,
        int end, int bottom, int word, string edges, int storedHeight, int right)
    {
        var doc = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        var bytes = doc.InsertControl(new("", section, kind, "Drawing", new(left, top, width, height)));
        if (end != section)
        {
            doc = ReportDocument.Open(bytes);
            bytes = doc.SetDrawingDestination(new(Named(doc, "Drawing").Id, end, bottom));
        }
        var stored = Drawing(bytes, "Drawing");
        Assert.Equal((word, edges, (byte)0, width, storedHeight, end, right, bottom),
            (stored.Word, stored.Edges, stored.Byte24, stored.Width, stored.Height, stored.Section, stored.Right, stored.Bottom));
    }

    [Theory]
    [InlineData(200, 160)]
    [InlineData(20, 20)]
    public void MovingAnEndIntoALaterSectionStoresTheDistanceFromTheTopToTheEndBottom(int bottom, int height)
    {
        // Both drawings start 40 twips into the group header and end in the group footer (section 4).
        // An end above the top is stored as a positive distance, as SP40 saves it.
        var bytes = Fixture("GroupDrawings.rpt");
        foreach (var name in new[] { "GroupGuide", "GroupFrame" })
        {
            var doc = ReportDocument.Open(bytes);
            bytes = doc.SetDrawingDestination(new(Named(doc, name).Id, 4, bottom));
        }
        var guide = Drawing(bytes, "GroupGuide");
        var frame = Drawing(bytes, "GroupFrame");
        Assert.Equal((4, bottom, height, 0x0000, "01000000"), (guide.Section, guide.Bottom, guide.Height, guide.Word, guide.Edges));
        Assert.Equal((4, bottom, height, 0xFFFF, "01010101"), (frame.Section, frame.Bottom, frame.Height, frame.Word, frame.Edges));

        // The end can move again, and moving it rewrites the height.
        var reopened = ReportDocument.Open(bytes);
        var line = Named(reopened, "GroupGuide");
        Assert.True(line.CanSetDestination);
        Assert.Equal(140, Drawing(reopened.SetDrawingDestination(new(line.Id, 4, 180)), "GroupGuide").Height);
    }

    private const string Straight = "Only vertical or horizontal lines are supported.";
    private const string OwnSectionRefusal = Straight + " Give the line a width of 0 or a height of 0.";
    private const string SpanningRefusal = Straight + " A line that ends in another section must have a width of 0.";
    private const string HorizontalEnd = Straight + " A horizontal line ends in its own section, level with its start.";
    private const string EndBelowTop = "Choose an endpoint below the top of the drawing, with a height of up to 65,535 twips.";

    [Fact]
    public void InsertingALineWithBothAWidthAndAHeightIsRefused()
    {
        // RAS refuses such a line: "The line object's coordinates are not valid. Only vertical or
        // horizontal lines are supported." A box takes both.
        var doc = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        Assert.Equal(OwnSectionRefusal,
            Assert.Throws<ArgumentException>(() => doc.InsertControl(new("", 2, "Line", "Diagonal", new(4900, 40, 1000, 160)))).Message);
        Assert.Equal(new ObjectBounds(4900, 40, 1000, 160),
            Named(ReportDocument.Open(doc.InsertControl(new("", 2, "Box", "Frame", new(4900, 40, 1000, 160)))), "Frame").Bounds);
    }

    [Theory]
    [InlineData(1000, 0, 1000, 160)]
    [InlineData(0, 160, 200, 160)]
    [InlineData(1000, 0, 0, 160)]
    [InlineData(0, 160, 1000, 0)]
    public void ABoundsEditCannotGiveALineBothAWidthAndAHeight(int width, int height, int newWidth, int newHeight)
    {
        // RAS refuses a horizontal line given a height and a vertical line given a width. Turning one
        // into the other stays possible.
        var doc = ReportDocument.Open(ReportDocument.Open(Fixture("GroupDrawings.rpt"))
            .InsertControl(new("", 2, "Line", "Drawing", new(4900, 40, width, height))));
        var line = Named(doc, "Drawing");
        var resized = line.Bounds with { Width = newWidth, Height = newHeight };
        if (newWidth != 0 && newHeight != 0)
        {
            Assert.Equal(OwnSectionRefusal, Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { Bounds = { [line.Id] = resized } })).Message);
            // The format editor's size fields take the same path.
            var target = new FormatTarget("", line.FormatIndex!.Value) { FormatDialog = true };
            var key = width == 0 ? "Width" : "Height";
            Assert.Equal(OwnSectionRefusal, Assert.Throws<ArgumentException>(() =>
                doc.SetObjectFormat(new(target, [new(key, (width == 0 ? newWidth : newHeight).ToString())]))).Message);
        }
        else Assert.Equal(resized, Named(ReportDocument.Open(doc.SaveDesign(new() { Bounds = { [line.Id] = resized } })), "Drawing").Bounds);
    }

    [Fact]
    public void ALineThatEndsInAnotherSectionCannotGetAWidth()
    {
        // GroupGuide is a vertical line from the group header to the group footer. RAS refuses to give
        // such a line a width; SP40 would print it as a diagonal.
        var doc = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        var guide = Named(doc, "GroupGuide");
        Assert.True(guide.VerticalBoundsReadOnly);
        Assert.Equal(SpanningRefusal, Assert.Throws<ArgumentException>(() =>
            doc.SaveDesign(new() { Bounds = { [guide.Id] = guide.Bounds with { Width = 300 } } })).Message);
        var moved = doc.SaveDesign(new() { Bounds = { [guide.Id] = guide.Bounds with { Left = 900 } } });
        Assert.Equal(guide.Bounds with { Left = 900 }, Named(ReportDocument.Open(moved), "GroupGuide").Bounds);
    }

    [Fact]
    public void AHorizontalLineCannotEndBelowItsStartOrInAnotherSection()
    {
        // SP40 prints a horizontal line whose end lies in another section as a diagonal, and RAS keeps
        // the end of a horizontal line in its own section when asked to move it. Vertical lines and
        // boxes can still end in another section.
        var doc = ReportDocument.Open(ReportDocument.Open(Fixture("GroupDrawings.rpt"))
            .InsertControl(new("", 2, "Line", "HSpan", new(4900, 100, 1000, 0))));
        var line = Named(doc, "HSpan");
        Assert.False(line.CanSetDestination);
        foreach (var (section, bottom) in new[] { (4, 100), (3, 60), (2, 160) })
            Assert.Equal("Only vertical or horizontal lines are supported. A horizontal line ends in its own section, level with its start.",
                Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, section, bottom))).Message);
        Assert.True(Named(doc, "GroupGuide").CanSetDestination && Named(doc, "GroupFrame").CanSetDestination);
    }

    [Fact]
    public void AWordZeroLineStoredWithBothAWidthAndAHeightKeepsItsRecordAndCanMove()
    {
        // RAS stores such a line (DiagV in R-019 r2 SapAuthoredWithDiagonals.rpt, word 0, W800 H200), and
        // SP40 prints it as a diagonal from its placement by the stored width to the stored bottom
        // (r2 sap-print-of-stored-diagonals-measure.txt: (111,84.1) to (151,94.1)). Opening, saving
        // without edits and restyling leave the record alone; a move shifts its end with it and keeps the
        // kind word and border edges. Any new size must make the line straight.
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "Diagonal", new(1500, 40, 0, 160)));
        var bytes = SetTail(inserted, "Diagonal", 2, 2300, 240, 200, 800);
        Assert.Equal((0x0000, "01000000", 800, 200, 2300, 240), Saved(bytes, "Diagonal"));
        var doc = ReportDocument.Open(bytes);
        var line = Named(doc, "Diagonal");
        Assert.Equal((new ObjectBounds(1500, 40, 800, 200), false), (line.Bounds, line.CanSetDestination));
        Assert.Equal(bytes, doc.SaveDesign(new()));

        var restyled = doc.SaveDesign(new() { DrawingStyles = { [line.Id] = line.DrawingStyle! with { Color = "#102030" } } });
        Assert.Equal((0x0000, "01000000", 800, 200, 2300, 240), Saved(restyled, "Diagonal"));
        Assert.Equal("#102030", Named(ReportDocument.Open(restyled), "Diagonal").DrawingStyle!.Color);

        var moved = doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Left = 1700, Top = 60 } } });
        Assert.Equal((0x0000, "01000000", 800, 200, 2500, 260), Saved(moved, "Diagonal"));
        Assert.Equal(new ObjectBounds(1700, 60, 800, 200), Named(ReportDocument.Open(moved), "Diagonal").Bounds);

        foreach (var resized in new[] { line.Bounds with { Width = 600 }, line.Bounds with { Height = 100 } })
            Assert.Equal(OwnSectionRefusal, Assert.Throws<ArgumentException>(() =>
                doc.SaveDesign(new() { Bounds = { [line.Id] = resized } })).Message);
        var straight = doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Height = 0 } } });
        Assert.Equal((0x0001, "00000100", 800, 0, 2300, 40), Saved(straight, "Diagonal"));
        // RAS accepts its end at its own top and stores a horizontal line there (review-141-676fdb5/
        // refusals-vs-sap/ras-attempts-676fdb5.json, diagonals attempt 1: DiagV Bottom 40 gives W800 H0).
        // RptStudio stores the same line as the height-0 edit does (review of 676fdb5, R-1).
        Assert.Equal(straight, doc.SetDrawingDestination(new(line.Id, 2, 40)));
        // Any other end cannot move while it has a width; the message names the edit that makes it possible.
        Assert.Equal(Straight + " Give the line a width of 0 before you move its end.",
            Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, 2, 300))).Message);
        // An end above its top, or more than 65,535 twips below it, stays refused after that edit, so it gets
        // that refusal at once, as on main (review of 4b0d128, ED-1).
        foreach (int bottom in new[] { 20, 40 + 65_536 })
            Assert.Equal(EndBelowTop, Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, 2, bottom))).Message);
        var upright = ReportDocument.Open(doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Width = 0 } } }));
        Assert.True(Named(upright, "Diagonal").CanSetDestination);
        foreach (var (section, bottom) in new[] { (4, 20), (2, 40 + 65_535) })
        {
            Assert.Equal(Straight + " Give the line a width of 0 before you move its end.",
                Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, section, bottom))).Message);
            var changed = Drawing(upright.SetDrawingDestination(new(Named(upright, "Diagonal").Id, section, bottom)), "Diagonal");
            Assert.Equal((section, bottom), (changed.Section, changed.Bottom));
        }
        Assert.Equal(EndBelowTop, Assert.Throws<ArgumentException>(() =>
            upright.SetDrawingDestination(new(Named(upright, "Diagonal").Id, 2, 20))).Message);
        var ended = Drawing(upright.SetDrawingDestination(new(Named(upright, "Diagonal").Id, 2, 300)), "Diagonal");
        Assert.Equal((0x0000, 0, 260, 2, 1500, 300), (ended.Word, ended.Width, ended.Height, ended.Section, ended.Right, ended.Bottom));
    }

    [Fact]
    public async Task AWordOneLineIsReadAsAHorizontalLineAtItsTop()
    {
        // RAS stores Diag in R-019 r2 SapAuthoredWithDiagonals.rpt with word 1, W1000 H160, its right at
        // left + width and its bottom at its top. SP40 prints it as a horizontal line at its top
        // (r2 sap-print-of-stored-diagonals-measure.txt: x186..236 at y84.6 and y126.6), and it prints a
        // word-1 line whose right lies at its left with no length (print-regression GuideTail200-x3).
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "Diag", new(3000, 40, 1000, 0)));
        var bytes = SetTail(inserted, "Diag", 2, 4000, 40, 160);
        Assert.Equal((0x0001, "00000100", 1000, 160, 4000, 40), Saved(bytes, "Diag"));
        var doc = ReportDocument.Open(bytes);
        var line = Named(doc, "Diag");
        Assert.Equal((new ObjectBounds(3000, 40, 1000, 0), false), (line.Bounds, line.CanSetDestination));
        Assert.Equal(HorizontalEnd, Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, 2, 20))).Message);
        using (var rows = JsonDocument.Parse(Fixture("CustomerGroups.json")))
        using (var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(bytes, rows.RootElement)).Pdf))
        {
            var page = Assert.Single(pdf.GetPages());
            var strokes = Paths(page, 0).Where(p => p.Left > 180 && p.Left < 192).OrderBy(p => p.Top).ToArray();
            Assert.Equal(2, strokes.Length);
            Assert.All(strokes, p => Assert.True(Math.Abs(p.Left - 186) <= .1 && Math.Abs(p.Right - 236) <= .1 && p.Height < .1));
            Assert.Equal(new[] { 84.6, 126.6 }, strokes.Select(p => Math.Round(page.Height - p.Top, 1)).Order());
        }

        // A move keeps the stored record and shifts its end; a new width stores the line as SP40 saves a
        // horizontal line (EachComparedDrawingIsStoredAsSp40SavesIt, row 2).
        var moved = doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Left = 3200, Top = 60 } } });
        Assert.Equal((0x0001, "00000100", 1000, 160, 4200, 60), Saved(moved, "Diag"));
        Assert.Equal(new ObjectBounds(3200, 60, 1000, 0), Named(ReportDocument.Open(moved), "Diag").Bounds);
        var shorter = doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Width = 600 } } });
        Assert.Equal((0x0001, "00000100", 600, 0, 3600, 40), Saved(shorter, "Diag"));

        var dot = ReportDocument.Open(SetTail(inserted, "Diag", 2, 3000, 200, 160));
        Assert.Equal(new ObjectBounds(3000, 40, 0, 0), Named(dot, "Diag").Bounds);
    }

    [Fact]
    public void AStoredHorizontalLineThatEndsInALaterSectionCanMoveSidewaysAndBack()
    {
        // RAS adds such a line and SP40 stores it with word 0, its pattern in the top edge and the right
        // of its end at its left. A sideways move keeps that form. Its width cannot change, and a width
        // of 0 would leave it with no size. RAS moves its end back to its own section, level with its top
        // (review-141-f71025b-verify-R141REF04: attempt3.rpt), and SP40 prints the result as a horizontal
        // line (C1-attempt3-base: x281..331 at y87.6 and y129.6).
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "HSpan", new(4900, 100, 1000, 0)));
        var bytes = SetTail(inserted, "HSpan", 4, 4900, 100, 0, word: 0);
        Assert.Equal((0x0000, "00000100", 1000, 0, 4900, 100), Saved(bytes, "HSpan"));
        var doc = ReportDocument.Open(bytes);
        var line = Named(doc, "HSpan");
        Assert.Equal((4, true, true), (line.Stroke!.EndSection, line.VerticalBoundsReadOnly, line.CanSetDestination));
        Assert.Equal(bytes, doc.SaveDesign(new()));

        var moved = doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Left = 5000 } } });
        Assert.Equal((0x0000, "00000100", 1000, 0, 5000, 100), Saved(moved, "HSpan"));
        Assert.Equal(4, Drawing(moved, "HSpan").Section);

        Assert.Equal(HorizontalEnd, Assert.Throws<ArgumentException>(() =>
            doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Width = 800 } } })).Message);
        Assert.Equal("Give the drawing a nonzero width or height.", Assert.Throws<ArgumentException>(() =>
            doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Width = 0 } } })).Message);
        foreach (var (section, bottom) in new[] { (4, 180), (2, 160), (3, 100) })
            Assert.Equal(HorizontalEnd, Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, section, bottom))).Message);
        Assert.Equal(bytes, doc.SetDrawingDestination(new(line.Id, 4, 100)));

        // SP40 saves a horizontal line it draws with word 1, the top edge and its right at left + width
        // (EachComparedDrawingIsStoredAsSp40SavesIt, row 2), and prints this end as a horizontal line in
        // the group header (R-019 round 3, R3-AfterEdits: HSpan).
        var back = doc.SetDrawingDestination(new(line.Id, 2, 100));
        Assert.Equal((0x0001, "00000100", 1000, 0, 5900, 100), Saved(back, "HSpan"));
        Assert.Equal(2, Drawing(back, "HSpan").Section);
        var reopened = Named(ReportDocument.Open(back), "HSpan");
        Assert.Equal((new ObjectBounds(4900, 100, 1000, 0), null, false), (reopened.Bounds, reopened.Stroke!.EndSection, reopened.VerticalBoundsReadOnly));
    }

    [Theory]
    [InlineData(40, 0)]
    [InlineData(180, 160)]
    [InlineData(180, -160)]
    public void AHorizontalLineThatMainMovedIntoALaterSectionKeepsItsWordWhenItMoves(int bottom, int height)
    {
        // Main stored a horizontal line whose end moved into the group footer with word 1, the top edge,
        // its stored height and its right at left + width (review-141-f71025b-refusals P11-main-written-
        // hspan.rpt). SP40 prints it as a horizontal line at its top. RAS moves it with word 1 kept, the
        // move added to its right and its end section set back to its own (refusals/ras-attempts-main-
        // hspan.json); RptStudio keeps the end section. SP40 prints the moved line horizontal either way
        // (R-019 round 3, R3-AfterEdits: HMain and DMine, moved by RptStudio). A move keeps a negative
        // stored height as well, as main keeps it (review of 4b0d128, TM-2; no SP40 file on disk holds
        // that form, so this row pins main's record, not SP40's).
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "HMain", new(4900, 40, 1000, 0)));
        var bytes = SetTail(inserted, "HMain", 4, 5900, bottom, height, word: 1);
        var doc = ReportDocument.Open(bytes);
        var line = Named(doc, "HMain");
        Assert.Equal((4, true), (line.Stroke!.EndSection, line.VerticalBoundsReadOnly));
        var moved = doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Left = 5000 } } });
        var stored = Drawing(moved, "HMain");
        Assert.Equal((0x0001, "00000100", 1000, height, 4, 6000, bottom), (stored.Word, stored.Edges, stored.Width, stored.Height, stored.Section, stored.Right, stored.Bottom));

        // Its end moves back level with its start, as RAS allows.
        var back = Drawing(doc.SetDrawingDestination(new(line.Id, 2, 40)), "HMain");
        Assert.Equal((0x0001, "00000100", 1000, 0, 2, 5900, 40), (back.Word, back.Edges, back.Width, back.Height, back.Section, back.Right, back.Bottom));

        // A new width and another end name that same edit, with or without a stored height (review of
        // 676fdb5, R-4: SP40 reads this word-1 line as a horizontal line at its top, so a width of 0, which
        // would make it a vertical span, is not the edit to name). The VS Code document test and
        // tools/Test-DrawingStyles.ps1 pin the editors' copy of the bounds message.
        Assert.Equal(HorizontalEnd, Assert.Throws<ArgumentException>(() =>
            doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Width = 1200 } } })).Message);
        Assert.Equal(HorizontalEnd, Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, 4, 100))).Message);
    }

    // tests/fixtures/SpanningLines.rpt is an invented report that RptStudio makes from its own blank report
    // (src/RptStudio.Core/BlankReport.rpt). Its one line, HSpan, has a width and ends in the Details
    // section, stored as main stored a horizontal line whose end moved into a later section. RptStudio no
    // longer writes that form, so tools/Test-DrawingStyles.ps1 opens this file to check the Visual Studio
    // inspector's refusals for it (review of 676fdb5, R-2).
    internal static byte[] CreateSpanningLinesSample() =>
        SetTail(ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(new("", 0, "Line", "HSpan", new(1440, 120, 2880, 0))),
            "HSpan", 2, 4320, 240, 0, word: 1);

    [Fact]
    public void TheSpanningLinesFixtureHoldsMainsHorizontalLineThatEndsInALaterSection()
    {
        byte[] sample = Fixture("SpanningLines.rpt");
        Assert.Equal(CreateSpanningLinesSample(), sample);
        Assert.Equal((0x0001, "00000100", 2880, 0, 4320, 240), Saved(sample, "HSpan"));
        var doc = ReportDocument.Open(sample);
        var line = Named(doc, "HSpan");
        Assert.Equal((new ObjectBounds(1440, 120, 2880, 0), 2, true, true, true, false),
            (line.Bounds, line.Stroke!.EndSection, line.Stroke.EndsAtTop, line.VerticalBoundsReadOnly, line.CanSetBounds, line.Stroke.Rising));
        Assert.Equal(sample, doc.SaveDesign(new()));
        // The engine messages that Test-DrawingStyles.ps1 expects from the Visual Studio inspector.
        Assert.Equal(HorizontalEnd, Assert.Throws<ArgumentException>(() =>
            doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Width = 3000 } } })).Message);
        Assert.Equal("Give the drawing a nonzero width or height.", Assert.Throws<ArgumentException>(() =>
            doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Width = 0 } } })).Message);
    }

    [Fact]
    public void HistoricalHorizontalLinesExposeEndsAtTopAndStayByteIdenticalOnOpenAndSave()
    {
        byte[] groupDrawings = Fixture("GroupDrawings.rpt");
        var groupDoc = ReportDocument.Open(groupDrawings);
        Assert.Equal(groupDrawings, groupDoc.SaveDesign(new()));
        var guide = Named(groupDoc, "GroupGuide");
        var frame = Named(groupDoc, "GroupFrame");
        Assert.True(guide.Stroke!.EndsAtTop);
        Assert.False(guide.Stroke.Rising);
        Assert.False(frame.Stroke!.EndsAtTop);

        // Moving a historical word-1 vertical guide normalizes it to word 0, clearing EndsAtTop.
        byte[] movedGuide = groupDoc.SaveDesign(new() { Bounds = { [guide.Id] = guide.Bounds with { Left = 780 } } });
        Assert.False(Named(ReportDocument.Open(movedGuide), "GroupGuide").Stroke!.EndsAtTop);

        // A historical word-1 horizontal line with nonzero stored height still exposes EndsAtTop
        // and clears it once its end returns to its own section.
        byte[] withHeight = SetTail(
            groupDoc.InsertControl(new("", 2, "Line", "HMain", new(4900, 40, 1000, 0))),
            "HMain", 4, 5900, 180, -160, word: 1);
        var hDoc = ReportDocument.Open(withHeight);
        Assert.Equal(withHeight, hDoc.SaveDesign(new()));
        var hMain = Named(hDoc, "HMain");
        Assert.True(hMain.Stroke!.EndsAtTop);
        Assert.False(hMain.Stroke.Rising);

        byte[] returned = hDoc.SetDrawingDestination(new(hMain.Id, 2, 40));
        var back = Named(ReportDocument.Open(returned), "HMain");
        Assert.False(back.Stroke!.EndsAtTop);
        Assert.Null(back.Stroke.EndSection);

        // A word-0 cross-section diagonal keeps EndsAtTop false.
        byte[] diagonal = SetTail(withHeight, "HMain", 4, 4900, 180, 160, word: 0);
        Assert.False(Named(ReportDocument.Open(diagonal), "HMain").Stroke!.EndsAtTop);
    }

    [Fact]
    public void ALineWithAWidthThatEndsInALaterSectionNamesItsEndBackWhateverItsWord()
    {
        // The same line with word 0 and a height. RAS writes this form (review-141-verify-R141REF03/
        // DiagV-end-gf-180/ras-saved.rpt: word 0, W800 H200, its end in the group footer), and SP40 prints
        // it as a diagonal to its end (DiagV-end-gf-180/sap.pdf, review-141-f71025b-tests/sp40/
        // DMainHeadMoved and review-141-f71025b-native/C1-span). This test pins only its messages.
        // The editors see no kind word, so the engine names the edit by the width alone: the end
        // moves back level with the start
        // (review of 676fdb5, R-4), and RptStudio then stores it as RAS stores such an end, a horizontal
        // line with word 1.
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "HWord0", new(4900, 40, 1000, 0)));
        var doc = ReportDocument.Open(SetTail(inserted, "HWord0", 4, 4900, 180, 160, word: 0));
        var line = Named(doc, "HWord0");
        Assert.Equal((new ObjectBounds(4900, 40, 1000, 160), true), (line.Bounds, line.VerticalBoundsReadOnly));
        Assert.Equal(HorizontalEnd, Assert.Throws<ArgumentException>(() =>
            doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Width = 1200 } } })).Message);
        Assert.Equal(HorizontalEnd, Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, 4, 100))).Message);
        Assert.Equal((0x0001, "00000100", 1000, 0, 5900, 40), Saved(doc.SetDrawingDestination(new(line.Id, 2, 40)), "HWord0"));
    }

    [Theory]
    [InlineData(4900, 40, 200, 100, 281, 291, 84.6, 126.6)]
    [InlineData(2000, 40, 200, 100, 136, 146, 84.6, 126.6)]
    [InlineData(3400, 40, 100, 100, 206, 211, 84.6, 126.6)]
    [InlineData(5000, 40, 259, 100, 286, 298.95, 84.6, 126.6)]
    [InlineData(8000, 200, 50, 40, 436, 438.5, 92.6, 134.6)]
    public async Task AHorizontalLineThatMainMovedIntoALaterSectionPrintsHorizontalAtItsTop(int left, int top, int width, int bottom,
        double x0, double x1, double first, double second)
    {
        // Main stored this line with word 1, the top edge, height 0 and its right at left + width when its
        // end moved into the group footer. SP40 prints it horizontal at its top, as main does, also when it
        // is narrower than the rest of the 300-twip group header: review-141-676fdb5/print-regression/sp40/
        // H1/sap.pdf (L4900 T40 W200: x281..291 at y84.6 and y126.6) and review-141-676fdb5/verify-native-
        // format-vs-sap-1/sp40-V2.pdf (V_W200, V_W100, V_W259 and V_T200W50). The print must not give it a
        // height, which would draw it as a vertical stroke (review of 676fdb5, F1).
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "HShort", new(left, top, width, 0)));
        var bytes = SetTail(inserted, "HShort", 4, left + width, bottom, 0, word: 1);
        Assert.Equal((0x0001, "00000100", width, 0, left + width, bottom), Saved(bytes, "HShort"));
        Assert.Equal(new[] { (x0, x1, first, first), (x0, x1, second, second) }, await BlackStrokes(bytes, x0));
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(0, -100)]
    [InlineData(200, 100)]
    public async Task AWordZeroLineRunsFromTheHeaderIntoItsGroupFooter(int height, int width)
    {
        // R-019 S_HSS and R-042 V7a..e. The second group has one more detail row.
        // The horizontal distance is the magnitude of the stored width.
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "HShort", new(3400, 100, 100, 0)));
        var bytes = SetTail(inserted, "HShort", 4, 3400, 100, height, width, word: 0);
        Assert.Equal((0x0000, "00000100", width, height, 3400, 100), Saved(bytes, "HShort"));
        Assert.Equal(new[] { (206.0, 211.0, 87.1, 114.1), (206.0, 211.0, 129.1, 168.1) }, await BlackStrokes(bytes, 206));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0xffff)]
    public async Task AnUnknownKindKeepsItsOwnStoredSizeAndPrintsLevel(int word)
    {
        // R-052 XN. Make the tail and header disagree to distinguish the two readings.
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "Unknown", new(4900, 40, 0, 160)));
        var bytes = SetTail(inserted, "Unknown", 2, 5400, 140, 160, 1000, word);
        Assert.Equal(new ObjectBounds(4900, 40, 1000, 160), Named(ReportDocument.Open(bytes), "Unknown").Bounds);
        Assert.Equal(new[] { (281.0, 331.0, 84.6, 84.6), (281.0, 331.0, 126.6, 126.6) }, await BlackStrokes(bytes, 281));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    public async Task AWordZeroDiagonalContinuesAcrossPagesFromStartToGroupFooter(int storedHeight)
    {
        // SP40 m3-modes head-m3__long (evidence/review-141-676fdb5/native-format-vs-sap/sap/m3-modes/head-m3__long.pdf):
        // a cross-section word-0 diagonal in a single nonrepeating group runs from (L, GH+T) to (L+|W|, bodyBottom)
        // on its start page, from (L, bodyTop) to (L+|W|, bodyBottom) on middle pages, and from (L, bodyTop) to
        // (L+|W|, GF+EndBottom) on its final page, with no 0.5 pt stroke shift.
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "Across", new(3400, 100, 100, 0)));
        var template = SetTail(inserted, "Across", 4, 3400, 100, storedHeight, word: 0);
        using var input = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var data = JsonSerializer.SerializeToElement(new { rows = Enumerable.Repeat(input.RootElement.GetProperty("rows")[0], 130) });
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(template, data)).Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        var strokes = pdf.GetPages().Select(page =>
        {
            var stroke = Assert.Single(Paths(page, 0), p => Math.Abs(p.Left - 206) <= .1);
            return (Math.Round(stroke.Left, 2), Math.Round(stroke.Right, 2),
                Math.Round(page.Height - stroke.Top, 1), Math.Round(page.Height - stroke.Bottom, 1));
        }).ToArray();
        // Start page: y = 87.1 (GH top 82.1 + 5 pt) to bodyBottom 775.0; middle: 52.1..775.0; last: 52.1..GF+5 pt.
        Assert.Equal((206.0, 211.0, 87.1, 775.0), strokes[0]);
        Assert.Equal((206.0, 211.0, 52.1, 775.0), strokes[1]);
        Assert.Equal((206.0, 211.0, 52.1), (strokes[2].Item1, strokes[2].Item2, strokes[2].Item3));
        Assert.True(strokes[2].Item4 > 52.1 && strokes[2].Item4 < 775.0);
    }

    [Fact]
    public async Task AStoredDiagonalCanExtendToTheSectionBottom()
    {
        // R-042 check X-ext. The header is 300 twips high. The start stays at 40.
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "Extended", new(1500, 40, 0, 160)));
        var bytes = SetTail(inserted, "Extended", 2, 1500, 240, 200, 800, extend: true);
        Assert.Equal(new[] { (111.0, 151.0, 84.1, 97.1), (111.0, 151.0, 126.1, 139.1) }, await BlackStrokes(bytes, 111));
    }

    [Fact]
    public async Task AStoredDiagonalEndingInThePreviousHeaderHasNoVisibleStroke()
    {
        // R-042 V7f. Keep the out-of-order record intact.
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "Earlier", new(1500, 40, 0, 160)));
        var bytes = SetTail(inserted, "Earlier", 1, 2300, 240, 200, 800);
        Assert.Empty(await BlackStrokes(bytes, 111));
        Assert.Equal(bytes, ReportDocument.Open(bytes).SaveDesign(new()));
    }

    [Fact]
    public async Task AWordZeroLineThatEndsInItsOwnSectionIsReadByItsStoredWidthWhateverItsRight()
    {
        // RAS's attempt3 (R-019/r2/sap/ExistingHorizontalSpan/attempt3.rpt): word 0, header W1000 H0, its
        // right at its left, in its own section. SP40 prints it as a 50 pt line (review-141-f71025b-native/
        // C1-attempt3-base/sap-input.pdf: x281..331 at y87.6 and y129.6), a horizontal line whose end stays
        // in its own section (review of 676fdb5, T-1).
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "HSpan", new(4900, 100, 1000, 0)));
        var bytes = SetTail(inserted, "HSpan", 2, 4900, 100, 0, word: 0);
        Assert.Equal((0x0000, "00000100", 1000, 0, 4900, 100), Saved(bytes, "HSpan"));
        var doc = ReportDocument.Open(bytes);
        var line = Named(doc, "HSpan");
        Assert.Equal((new ObjectBounds(4900, 100, 1000, 0), false), (line.Bounds, line.CanSetDestination));
        Assert.Equal(new[] { (281.0, 331.0, 87.6, 87.6), (281.0, 331.0, 129.6, 129.6) }, await BlackStrokes(bytes, 281));
        Assert.Equal(HorizontalEnd, Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, 4, 180))).Message);
        Assert.Equal(bytes, doc.SetDrawingDestination(new(line.Id, 2, 100)));

        // Header width 600 with its right 1,000 twips from its left: SP40 prints 30 pt (R-019 round 3,
        // M1-Word0WidthVsRight/sap-input.pdf: x186..216 at y87.6 and y129.6).
        var wide = SetTail(ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "W0Wide", new(3000, 100, 600, 0))),
            "W0Wide", 2, 4000, 100, 0, word: 0);
        Assert.Equal(new ObjectBounds(3000, 100, 600, 0), Named(ReportDocument.Open(wide), "W0Wide").Bounds);
        Assert.Equal(new[] { (186.0, 216.0, 87.6, 87.6), (186.0, 216.0, 129.6, 129.6) }, await BlackStrokes(wide, 186));
    }

    [Theory]
    [InlineData(1500, 40, 200, 700, 240, 111.0, 151.0)]
    [InlineData(1500, 40, 200, 2300, 240, 111.0, 151.0)]
    [InlineData(2300, 240, -200, 1500, 40, 151.0, 191.0)]
    public async Task AWordZeroLineWithANegativeStoredWidthIsReadFromItsPlacement(int left, int top, int height, int right, int bottom,
        double x0, double x1)
    {
        // R-042's probe stores RAS's DiagV (word 0, the left edge, its end in its own section) with width -800:
        // V2 with its right at left - 800, V2b with its right at left + 800, and V4 from its other end
        // (L2300 T240 H-200, right 1500, bottom 40). SP40 reads each from its placement by the width, whatever
        // its sign, and prints a diagonal from (left, the upper of top and bottom) over 800 twips
        // (evidence/R-042/probe/report.md, "Measured print rule for word 0000"): R-042/probe/sap/V2/
        // sap-input.pdf and V2b/sap-input.pdf at x111..151, V4/sap-input.pdf at x151..191, each from y84.1 to
        // y94.1 and from y126.1 to y136.1.
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "DiagV", new(left, top, 0, 40)));
        var bytes = SetTail(inserted, "DiagV", 2, right, bottom, height, width: -800, word: 0);
        Assert.Equal((0x0000, "01000000", -800, height, right, bottom), Saved(bytes, "DiagV"));
        var doc = ReportDocument.Open(bytes);
        var line = Named(doc, "DiagV");
        Assert.Equal(new ObjectBounds(left, 40, 800, 200), line.Bounds);
        Assert.Equal(new[] { (x0, x1, 84.1, 94.1), (x0, x1, 126.1, 136.1) }, await BlackStrokes(bytes, x0));

        // The edits that build on this reading keep the line at its placement, as main keeps it: its end at
        // its own top stores a horizontal line there (V4 already stores that end, so nothing changes), a
        // width of 0 a vertical line, and a move keeps the record and shifts its end with it.
        var ended = doc.SetDrawingDestination(new(line.Id, 2, 40));
        if (bottom == 40) Assert.Equal(bytes, ended);
        else
        {
            Assert.Equal((0x0001, "00000100", 800, 0, left + 800, 40), Saved(ended, "DiagV"));
            Assert.Equal(new ObjectBounds(left, 40, 800, 0), Named(ReportDocument.Open(ended), "DiagV").Bounds);
        }
        var upright = doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Width = 0 } } });
        Assert.Equal((0x0000, "01000000", 0, 200, left, 240), Saved(upright, "DiagV"));
        var moved = doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Left = left + 100 } } });
        Assert.Equal((0x0000, "01000000", -800, height, right + 100, bottom), Saved(moved, "DiagV"));
        Assert.Equal(new ObjectBounds(left + 100, 40, 800, 200), Named(ReportDocument.Open(moved), "DiagV").Bounds);
        Assert.Equal(new[] { (x0 + 5, x1 + 5, 84.1, 94.1), (x0 + 5, x1 + 5, 126.1, 136.1) }, await BlackStrokes(moved, x0 + 5));
    }

    [Theory]
    [InlineData("Line")]
    [InlineData("Box")]
    public void ADrawingReadWithNoSizeKeepsItsRecordWhenItMoves(string kind)
    {
        // Main stored a vertical line that ends in its own section with word 1 (R-019 inputs/StudioMain.rpt,
        // VLocal: word 1, W0 H160, right at its left, bottom 200). SP40 prints it as a horizontal line with
        // no length (review-141-676fdb5/native-format-vs-sap/compare-B0.txt, M_V: a dot at x321.5), and
        // RptStudio reads it so. RptStudio reads a box whose stored right and bottom lie at its placement
        // with no size as well, as SP40 reads a box from its stored right and bottom (R-019 sap/OwnVariants).
        // A move keeps the stored record, so the drawing stays in the file: the parser drops a drawing
        // stored with no width and no height (review of 676fdb5, T-2).
        string name = kind == "Line" ? "VLocal" : "BLocal";
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, kind, name, new(4800, 40, kind == "Line" ? 0 : 480, 160)));
        var bytes = kind == "Line" ? SetTail(inserted, name, 2, 4800, 200, 160, word: 1) : SetTail(inserted, name, 2, 4800, 40, 160);
        var before = Drawing(bytes, name);
        var doc = ReportDocument.Open(bytes);
        var drawing = Named(doc, name);
        Assert.Equal(new ObjectBounds(4800, 40, 0, 0), drawing.Bounds);
        var moved = doc.SaveDesign(new() { Bounds = { [drawing.Id] = drawing.Bounds with { Left = 4900 } } });
        Assert.Equal(before with { Right = 4900 }, Drawing(moved, name));
        Assert.Equal(new ObjectBounds(4900, 40, 0, 0), Named(ReportDocument.Open(moved), name).Bounds);
    }

    [Fact]
    public void ALineWhoseEndNamesAnEarlierSectionHasNoEditableEnd()
    {
        // A line whose tail names a section before its own cannot move or take a new size, so it has no end
        // that RptStudio can write, also not its own top (review of 676fdb5, R-5).
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 3, "Line", "Back", new(3000, 20, 1000, 0)));
        var doc = ReportDocument.Open(SetTail(inserted, "Back", 2, 4000, 20, 0, word: 1));
        var line = Named(doc, "Back");
        Assert.Equal((false, false), (line.CanSetBounds, line.CanSetDestination));
        foreach (var (section, bottom) in new[] { (3, 20), (4, 100) })
            Assert.Equal("Choose a drawing with an editable section endpoint.",
                Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, section, bottom))).Message);
    }

    [Fact]
    public void MovingAVerticalLineThatEndsInALaterSectionStoresItsRightAtItsLeft()
    {
        // SP40 saves a vertical line that ends in a later section with the right of its end at its left
        // (EachComparedDrawingIsStoredAsSp40SavesIt, rows 4, 6, 8 and 10), also when the file stored
        // another right. A move and an end move both store that form.
        var bytes = SetTail(Fixture("GroupDrawings.rpt"), "GroupGuide", 4, 500, 180, 140);
        var doc = ReportDocument.Open(bytes);
        var guide = Named(doc, "GroupGuide");
        Assert.True(guide.CanSetDestination);
        var moved = Drawing(doc.SaveDesign(new() { Bounds = { [guide.Id] = guide.Bounds with { Left = 820 } } }), "GroupGuide");
        Assert.Equal((0x0000, "01000000", 0, 140, 820, 180), (moved.Word, moved.Edges, moved.Width, moved.Height, moved.Right, moved.Bottom));
        var ended = Drawing(doc.SetDrawingDestination(new(guide.Id, 4, 100)), "GroupGuide");
        Assert.Equal((0x0000, "01000000", 0, 60, 720, 100), (ended.Word, ended.Edges, ended.Width, ended.Height, ended.Right, ended.Bottom));
    }

    [Fact]
    public void AMoveStoresThePositiveHeightOfADrawingThatEndsInALaterSection()
    {
        // RAS's first save stores the height of a drawing whose end lies above its top as a negative
        // number, and SP40's re-save stores it as a positive one (R-019 sap/R2ExistingDiagonals: VSpanUp
        // and BSpanUp H-100 in input.rpt, H100 in sap-resaved.rpt). A move of such a vertical line or box
        // stores it positive; a line with a width keeps its stored height, as main does
        // (AHorizontalLineThatMainMovedIntoALaterSectionKeepsItsWordWhenItMoves).
        var bytes = Fixture("GroupDrawings.rpt");
        foreach (var name in new[] { "GroupGuide", "GroupFrame" })
            bytes = SetTail(bytes, name, 4, name == "GroupGuide" ? 720 : 1560, 20, -20);
        var doc = ReportDocument.Open(bytes);
        foreach (var name in new[] { "GroupGuide", "GroupFrame" })
        {
            var drawing = Named(doc, name);
            Assert.True(drawing.CanSetDestination);
            var moved = Drawing(doc.SaveDesign(new() { Bounds = { [drawing.Id] = drawing.Bounds with { Left = drawing.Bounds.Left + 100 } } }), name);
            Assert.Equal((20, 4, 20), (moved.Height, moved.Section, moved.Bottom));
        }
    }

    [Fact]
    public void MovingAnEarlierVerticalLineStoresItAsVertical()
    {
        // GroupDrawings.rpt holds a vertical guide from an earlier RptStudio: word 1 and the top edge,
        // which SP40 reads as a horizontal line of no length. A move keeps the stored height, as SP40 does.
        var original = Drawing(Fixture("GroupDrawings.rpt"), "GroupGuide");
        Assert.Equal((0x0001, "00000100", 60), (original.Word, original.Edges, original.Height));
        var doc = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        var guide = Named(doc, "GroupGuide");
        var saved = doc.SaveDesign(new() { Bounds = { [guide.Id] = guide.Bounds with { Left = guide.Bounds.Left + 100 } } });
        var moved = Drawing(saved, "GroupGuide");
        Assert.Equal((0x0000, "01000000", 60, 4, 180, original.Right + 100),
            (moved.Word, moved.Edges, moved.Height, moved.Section, moved.Bottom, moved.Right));
        var reopened = Named(ReportDocument.Open(saved), "GroupGuide");
        Assert.Equal((4, 180, 1), (reopened.Stroke!.EndSection, reopened.Stroke.EndBottom, reopened.DrawingStyle!.Pattern));
    }

    [Fact]
    public void ResizingALineAcrossOrientationsMovesItsWordAndBorderEdge()
    {
        var bytes = ReportDocument.Open(Fixture("BasicSyntax.rpt")).InsertControl(new("", 0, "Line", "Drawing", new(30, 30, 0, 200)));
        foreach (var (width, height, word, edges) in new[] { (200, 0, 0x0001, "00000100"), (0, 300, 0x0000, "01000000") })
        {
            var doc = ReportDocument.Open(bytes);
            var line = Named(doc, "Drawing");
            bytes = doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Width = width, Height = height } } });
            var stored = Drawing(bytes, "Drawing");
            Assert.Equal((word, edges, 30 + width, 30 + height), (stored.Word, stored.Edges, stored.Right, stored.Bottom));
            Assert.Equal(1, Named(ReportDocument.Open(bytes), "Drawing").DrawingStyle!.Pattern);
        }
    }

    [Fact]
    public void AStyleEditOnAVerticalLineKeepsItsPatternInTheLeftEdge()
    {
        var bytes = ReportDocument.Open(Fixture("BasicSyntax.rpt")).InsertControl(new("", 0, "Line", "Drawing", new(30, 30, 0, 200)));
        var doc = ReportDocument.Open(bytes);
        var line = Named(doc, "Drawing");
        var saved = doc.SaveDesign(new() { DrawingStyles = { [line.Id] = line.DrawingStyle! with { Pattern = 3, Color = "#102030" } } });
        Assert.Equal((0x0000, "03000000"), (Drawing(saved, "Drawing").Word, Drawing(saved, "Drawing").Edges));
        var edited = Named(ReportDocument.Open(saved), "Drawing").DrawingStyle!;
        Assert.Equal((3, "#102030"), (edited.Pattern, edited.Color));
    }

    [Theory]
    [InlineData("GroupGuide", 900, 200, 60, 720, 40, 0, 160)]
    [InlineData("GroupGuide", 720, 20, 60, 720, 20, 0, 20)]
    [InlineData("GroupFrame", 600, 200, 60, 600, 40, 480, 160)]
    [InlineData("GroupFrame", 1560, 20, -20, 1080, 20, 480, 20)]
    public void ADrawingThatEndsInItsOwnSectionIsReadFromItsStoredRightAndBottom(string name, int right, int bottom, int storedHeight,
        int left, int top, int width, int height)
    {
        // Both drawings are placed 40 twips into the group header (section 2). SP40 reads a box from the
        // stored right and bottom, whatever the stored height, and swaps reversed ends (R-019 sap/
        // OwnReversedX and OwnVariants). It reads a word-0 line by its stored width to its stored bottom,
        // whatever its stored height and right (R-019 round 3, L2-GuideTail200-Word0 and
        // M1-Word0WidthVsRight).
        var bytes = SetTail(Fixture("GroupDrawings.rpt"), name, 2, right, bottom, storedHeight, word: name == "GroupGuide" ? 0 : null);
        Assert.Equal(storedHeight, Drawing(bytes, name).Height);
        var doc = ReportDocument.Open(bytes);
        var drawing = Named(doc, name);
        Assert.Null(drawing.Stroke!.EndSection);
        Assert.Equal(new ObjectBounds(left, top, width, height), drawing.Bounds);

        // An edit stores that reading with positive sizes, as SP40 saves it.
        var saved = doc.SaveDesign(new() { Bounds = { [drawing.Id] = drawing.Bounds with { Top = top + 20 } } });
        var stored = Drawing(saved, name);
        Assert.Equal((width, height, left + width, top + 20 + height, 2), (stored.Width, stored.Height, stored.Right, stored.Bottom, stored.Section));
        Assert.Equal(new ObjectBounds(left, top + 20, width, height), Named(ReportDocument.Open(saved), name).Bounds);
    }

    [Theory]
    [InlineData(0, 92.1, 134.1)]
    [InlineData(1, 84.1, 126.1)]
    public async Task ALineThatEndsInItsOwnSectionPrintsByItsKindWord(int word, double firstEnd, double secondEnd)
    {
        // Stored height 60, stored bottom 200, right at the left. SP40 prints the guide with word 0 to its
        // stored bottom, 160 twips (8 points) long in each group header (R-019 round 3,
        // L2-GuideTail200-Word0: y84.1..92.1 and y126.1..134.1), and with word 1 with no length
        // (print-regression GuideTail200-x3: y84.1 and y126.1).
        var bytes = SetTail(Fixture("GroupDrawings.rpt"), "GroupGuide", 2, 720, 200, word: word);
        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(bytes, rows.RootElement)).Pdf);
        var page = Assert.Single(pdf.GetPages());
        var guides = Paths(page, Guide).Select(p => (Math.Round(page.Height - p.Top, 1), Math.Round(page.Height - p.Bottom, 1))).Order().ToArray();
        Assert.Equal(new[] { (84.1, firstEnd), (126.1, secondEnd) }, guides);
        Assert.All(Paths(page, Guide), p => Assert.True(Math.Abs(p.Left - 72.5) <= .1 && Math.Abs(p.Right - 72.5) <= .1));
    }

    [Theory]
    [InlineData("GroupGuide", "Line", 0x0000, "01000000", 0, 260, 720)]
    [InlineData("GroupFrame", "Box", 0xFFFF, "01010101", 480, 0, 1560)]
    public async Task ADrawingWhoseEndLiesLevelWithItsTopInALaterSectionPrintsToItsEnd(string name, string kind, int word, string edges,
        int width, int height, int right)
    {
        // Both drawings start 40 twips into the group header. RAS stores such an end with height 0, and
        // SP40 keeps that height when it saves the report (R-019 round 3, M3-RasStore and M3-Sp40Resave:
        // VZero W0 H0 and BZero W480 H0). It prints both from their top to 40 twips into the group footer:
        // the line at y84.1..111.1 and y126.1..165.1, the box at y84.6..110.6 and y126.6..164.6.
        // RptStudio stores the box as SP40 does. Its parser drops a line of no width and no height, so it
        // stores the line with the rest of the group header (300 - 40 twips) as its height. SP40 prints
        // both as RptStudio stores them in full as well (R-019 round 3, R3-AfterEdits).
        var doc = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        var bytes = doc.SetDrawingDestination(new(Named(doc, name).Id, 4, 40));
        var stored = Drawing(bytes, name);
        Assert.Equal((word, edges, width, height, 4, right, 40), (stored.Word, stored.Edges, stored.Width, stored.Height, stored.Section, stored.Right, stored.Bottom));
        var reopened = Named(ReportDocument.Open(bytes), name);
        Assert.Equal((kind, 4, 40), (reopened.Kind, reopened.Stroke!.EndSection, reopened.Stroke.EndBottom));

        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(bytes, rows.RootElement)).Pdf);
        var page = Assert.Single(pdf.GetPages());
        // One extent per group; RptStudio draws a box as four edges on its outline, SP40 half a point inside.
        var printed = Paths(page, kind == "Line" ? Guide : Frame).GroupBy(p => page.Height - p.Top < 120)
            .Select(g => (g.Min(p => page.Height - p.Top), g.Max(p => page.Height - p.Bottom))).Order().ToArray();
        double inset = kind == "Line" ? 0 : .5;
        var expected = new[] { (84.1 + inset, 111.1 - inset), (126.1 + inset, 165.1 - inset) };
        Assert.True(expected.Length == printed.Length, string.Join("; ", printed));
        foreach (var (top, bottom) in printed.Zip(expected, (p, e) => (Math.Abs(p.Item1 - e.Item1), Math.Abs(p.Item2 - e.Item2))))
            Assert.True(top <= .6 && bottom <= .6, string.Join("; ", printed));
    }

    [Fact]
    public void AVerticalLineRestyledFromNoPatternKeepsItsPatternInTheLeftEdge()
    {
        // SP40 keeps a vertical line's pattern in the left border edge (InsertedDrawingsCarryTheKindWord-
        // AndBorderEdgeSp40Writes). The editors offer pattern 0 ("None"); a line set to None and then to
        // Dashed keeps its pattern in the left edge.
        var bytes = ReportDocument.Open(Fixture("BasicSyntax.rpt")).InsertControl(new("", 0, "Line", "Drawing", new(30, 30, 0, 200)));
        foreach (var pattern in new[] { 0, 3 })
        {
            var doc = ReportDocument.Open(bytes);
            var line = Named(doc, "Drawing");
            bytes = doc.SaveDesign(new() { DrawingStyles = { [line.Id] = line.DrawingStyle! with { Pattern = pattern } } });
        }
        Assert.Equal((0x0000, "03000000"), (Drawing(bytes, "Drawing").Word, Drawing(bytes, "Drawing").Edges));
    }

    [Fact]
    public async Task InExtendedModeALineEndsInALaterSectionAsTheDiagonalSapStoresAndPrints()
    {
        // R-042 V7a: RAS's own line from the group header to the group footer, L4900 T100 W1000 H0, tail
        // right 4900, bottom 100, end section 4, word 0, top edge. SP40 prints it from (281, 87.1) to
        // (331, 114.1) for the first group and (281, 129.1) to (331, 168.1) for the second, and its
        // saves keep the record.
        var doc = ReportDocument.Open(ReportDocument.Open(Fixture("GroupDrawings.rpt"))
            .InsertControl(new("", 2, "Line", "HSpan", new(4900, 100, 1000, 0))));
        var line = Named(doc, "HSpan");
        Assert.Equal(HorizontalEnd, Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, 4, 100))).Message);
        var bytes = doc.SetDrawingDestination(new(line.Id, 4, 100) { AllowDiagonalLines = true });
        var stored = Drawing(bytes, "HSpan");
        Assert.Equal((0x0000, "00000100", 1000, 0, 4, 4900, 100),
            (stored.Word, stored.Edges, stored.Width, stored.Height, stored.Section, stored.Right, stored.Bottom));
        var reopened = Named(ReportDocument.Open(bytes), "HSpan");
        Assert.True(reopened.IsDiagonal);
        Assert.Equal((4, 100), (reopened.Stroke!.EndSection, reopened.Stroke.EndBottom));
        Assert.Equal(new[] { (281.0, 331.0, 87.1, 114.1), (281.0, 331.0, 129.1, 168.1) }, await BlackStrokes(bytes, 281));

        // The editors insert it in one step, so one undo removes it.
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "HSpan", new(4900, 100, 1000, 0))
            { AllowDiagonalLines = true, EndSection = 4, EndBottomTwips = 100 });
        Assert.Equal(bytes, inserted);
    }

    [Fact]
    public async Task ALineStoredFromItsOtherEndStartsTheSpanningDiagonalWhereItShows()
    {
        // R-042 V4 stores DiagV from its other end (L2300 T240 H-200, right 1500, bottom 40) and SP40 shows
        // and prints it from (2300, 40). Ended in the group footer it starts there too: (L, T) to
        // (L + W, the end bottom) as in V7a, so x 151..191 and y 84.1 to 114.1, 126.1 to 168.1.
        var inserted = ReportDocument.Open(Fixture("GroupDrawings.rpt")).InsertControl(new("", 2, "Line", "DiagV", new(2300, 240, 0, 40)));
        var doc = ReportDocument.Open(SetTail(inserted, "DiagV", 2, 1500, 40, -200, width: -800, word: 0));
        var line = Named(doc, "DiagV");
        Assert.Equal(new ObjectBounds(2300, 40, 800, 200), line.Bounds);
        var bytes = doc.SetDrawingDestination(new(line.Id, 4, 100) { AllowDiagonalLines = true });
        Assert.Equal((0x0000, "00000100", 800, 0, 2300, 100), Saved(bytes, "DiagV"));
        var reopened = Named(ReportDocument.Open(bytes), "DiagV");
        Assert.Equal((2300, 40, 800), (reopened.Bounds.Left, reopened.Bounds.Top, reopened.Bounds.Width));
        Assert.Equal(new[] { (151.0, 191.0, 84.1, 114.1), (151.0, 191.0, 126.1, 168.1) }, await BlackStrokes(bytes, 151));
    }

    [Fact]
    public void ASpanningDiagonalStartsInTheFirstSectionOfItsGroupHeader()
    {
        // From a later section of a group header RptStudio prints only upright lines and boxes into the
        // footer, and no SP40 print of a diagonal from there is on file.
        var doc = ReportDocument.Open(Fixture("SavedChildLines.rpt"));
        Assert.Equal(["Group header 0", "Group header 0", "Group footer 0"], new[] { 2, 3, 5 }.Select(i => doc.Layout.Sections[i].Name));
        NewControl Diagonal(int section) => new("", section, "Line", "Span" + section, new(4900, 40, 1000, 0))
            { AllowDiagonalLines = true, EndSection = 5, EndBottomTwips = 40 };
        Assert.Equal(NativeShapeGeometry.LaterSectionOnly, Assert.Throws<ArgumentException>(() => doc.InsertControl(Diagonal(3))).Message);
        Assert.True(Named(ReportDocument.Open(doc.InsertControl(Diagonal(2))), "Span2").IsDiagonal);
    }

    [Theory]
    [InlineData(false, 4, 1000)]
    [InlineData(true, 2, 1000)]
    [InlineData(true, 1, 1000)]
    [InlineData(true, 4, 0)]
    [InlineData(true, 3, 1000)]
    [InlineData(true, 5, 1000)]
    public void ANewLineEndsInALaterSectionOnlyInExtendedModeWithAWidth(bool extended, int endSection, int width)
    {
        // Only from a group header to the footer of the same group: the one place SP40 printed this form
        // (R-042 V7a, V7e) and the one place RptStudio prints it.
        var doc = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        Assert.Equal(NativeShapeGeometry.LaterSectionOnly, Assert.Throws<ArgumentException>(() => doc.InsertControl(
            new("", 2, "Line", "HSpan", new(4900, 100, width, width == 0 ? 200 : 0))
            { AllowDiagonalLines = extended, EndSection = endSection, EndBottomTwips = 100 })).Message);
    }

    [Theory]
    [InlineData(2, null)]
    [InlineData(3, 0)]
    public void ASpanningDiagonalTakesOnlyAPatternSp40PrintsThere(int pattern, int? width)
    {
        // R-042: a double diagonal prints single and RAS refuses to edit it; dashed and dotted print at width 0.
        var doc = ReportDocument.Open(ReportDocument.Open(Fixture("GroupDrawings.rpt"))
            .InsertControl(new("", 2, "Line", "HSpan", new(4900, 100, 1000, 0))));
        var line = Named(doc, "HSpan");
        doc = ReportDocument.Open(doc.SaveDesign(new() { DrawingStyles = { [line.Id] = line.DrawingStyle! with { Pattern = pattern, WidthTwips = 40 } } }));
        line = Named(doc, "HSpan");
        var end = new DrawingDestination(line.Id, 4, 100) { AllowDiagonalLines = true };
        if (width == null) Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(end));
        else Assert.Equal((pattern, width), (Named(ReportDocument.Open(doc.SetDrawingDestination(end)), "HSpan").DrawingStyle!.Pattern,
            (int?)Named(ReportDocument.Open(doc.SetDrawingDestination(end)), "HSpan").DrawingStyle!.WidthTwips));
    }

    private sealed record Stored(int Word, string Edges, byte Byte24, int Width, int Height, int Section, int Right, int Bottom);

    private static Stored Drawing(byte[] file, string name)
    {
        var records = TslvReader.ReadAll(Payload(file));
        for (int i = 0; i < records.Count; i++)
        {
            var wrapper = records[i];
            if (wrapper.Tag is not (170 or 172)) continue;
            var drawing = wrapper.ParseChildren()[0];
            if (drawing.ParseChildren()[0].ReadMutf8String(16, out _) != name) continue;
            var shape = NativeShapeGeometry.Read(wrapper)!;
            var word = wrapper.Data.AsSpan(8 + drawing.Data.Length);
            var border = records.Skip(i + 1).TakeWhile(r => r.Tag != wrapper.Tag + 1).Single(r => r.Tag == 237).ParseChildren()[0].Data;
            return new(word.Length == 2 ? word[0] << 8 | word[1] : -1, Convert.ToHexString(border[..4]), border[24], shape.SignedWidth, shape.SignedHeight,
                shape.Section, shape.Right, shape.Bottom);
        }
        throw new InvalidOperationException("No drawing " + name);
    }

    private static (int Word, string Edges, int Width, int Height, int Right, int Bottom) Saved(byte[] file, string name)
    {
        var stored = Drawing(file, name);
        return (stored.Word, stored.Edges, stored.Width, stored.Height, stored.Right, stored.Bottom);
    }

    // Rewrite a drawing's end section, right and bottom, and its stored height; the stored width and
    // the kind word stay unless given.
    internal static byte[] SetTail(byte[] source, string name, int section, int right, int bottom, int height = 60,
        int? width = null, int? word = null, bool extend = false, string scope = "") =>
        ReplaceContents(source, scope, contents =>
        {
            var payload = ContentsCodec.Decode(contents);
            var wrapper = TslvReader.ReadAll(payload).Single(r => r.Tag is 170 or 172 &&
                r.ParseChildren()[0].ParseChildren()[0].ReadMutf8String(16, out _) == name);
            var drawing = wrapper.ParseChildren()[0];
            byte[] header = drawing.ParseChildren()[0].Data.ToArray();
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
            if (width is int w) BinaryPrimitives.WriteInt32BigEndian(header, w);
            var body = NativeControlWriter.Frame(169, [..NativeControlWriter.Frame(158, header), ..NativeControlWriter.UInt16(section),
                ..NativeShapeGeometry.Coordinate(right), ..NativeShapeGeometry.Coordinate(bottom),
                ..(extend ? NativeControlWriter.UInt16(1) : drawing.Data[^2..])]);
            byte[] kind = word is int k ? NativeControlWriter.UInt16(k) : wrapper.Data[(8 + drawing.Data.Length)..];
            var frame = NativeControlWriter.Frame(wrapper.Tag, [..body, ..kind]);
            return ContentsCodec.Encode([..payload[..wrapper.StreamOffset], ..frame, ..payload[(wrapper.StreamOffset + 8 + wrapper.Data.Length)..]], contents);
        });

    // The black strokes that start at x points when the report prints the CustomerGroups rows, as
    // (left, right, top, bottom) in points from the page top.
    private static async Task<(double, double, double, double)[]> BlackStrokes(byte[] bytes, double x)
    {
        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(bytes, rows.RootElement)).Pdf);
        var page = Assert.Single(pdf.GetPages());
        return Paths(page, 0).Where(p => Math.Abs(p.Left - x) <= .6)
            .Select(p => (Math.Round(p.Left, 2), Math.Round(p.Right, 2), Math.Round(page.Height - p.Top, 1), Math.Round(page.Height - p.Bottom, 1)))
            .Order().ToArray();
    }

    private static PdfRectangle[] Paths(Page page, int rgb) => page.Paths
        .Where(p => p.IsStroked && p.StrokeColor != null && ColorMatches(p.StrokeColor.ToRGBValues(), rgb))
        .Select(p => p.GetBoundingRectangle()!.Value).ToArray();

    private static bool ColorMatches((double R, double G, double B) c, int rgb) =>
        Math.Abs(c.R * 255 - (rgb >> 16)) < 1 && Math.Abs(c.G * 255 - ((rgb >> 8) & 255)) < 1
        && Math.Abs(c.B * 255 - (rgb & 255)) < 1;
}
