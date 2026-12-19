using System.Data;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using Majorsilence.Crystal.Runtime;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    internal const string BatchParameter = "Batch";

    // Build a redistributable native report with two unequal-width placements of the
    // grouped drawing template inside Details, linked by customer.account_code.
    public static byte[] CreateEmbeddedGroupDrawingsSample()
    {
        byte[] parentSource = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        byte[] childSource = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt"));
        using var file = new MemoryStream();
        file.Write(parentSource);
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        {
            using var contents = root.OpenStream("Contents");
            byte[] envelope = new byte[(int)contents.Length];
            contents.ReadExactly(envelope);
            byte[] original = ContentsCodec.Decode(envelope);
            int details = ReportDocument.Open(parentSource).Layout.Sections.Single(s => s.Name == "Details").FileIndex;
            byte[] ObjectHeader(string name, int width, int height) =>
                Frame(158, [..I32(width), ..I32(height), ..new byte[8], ..Str(name)]);
            byte[] Placement(string name, int left, int top, int width) => [
                ..Frame(163, [..ObjectHeader(name, width, 500), ..I32(7), ..U16(1), ..new byte[14]]),
                ..Frame(190, [..U16(left), ..U16(top)]),
                ..Frame(262, [..U16(7), ..Str("customer.account_code")]),
                ..Frame(164)];
            byte[] parent = AddObjects(original, details, 900, 2,
                [..Placement("WideGroups", 0, 300, 4600), ..Placement("NarrowGroups", 5000, 300, 3600)]);
            byte[] encodedParent = ContentsCodec.Encode(parent, envelope);
            contents.SetLength(0);
            contents.Position = 0;
            contents.Write(encodedParent);

            using var childRoot = RootStorage.Open(new MemoryStream(childSource));
            using var childStream = childRoot.OpenStream("Contents");
            byte[] childEnvelope = new byte[(int)childStream.Length];
            childStream.ReadExactly(childEnvelope);
            byte[] childOriginal = ContentsCodec.Decode(childEnvelope);
            var childRecords = TslvReader.ReadAll(childOriginal);
            var first = childRecords[0];
            first.ReadMutf8String(7, out int oldNameLength);
            byte[] title = Frame(100, [..first.Data.AsSpan(0, 7), ..Str("GroupDrawings.rpt"), ..first.Data.AsSpan(7 + oldNameLength)]);
            int fieldEnd = childRecords.First(r => r.Tag == 112).StreamOffset;
            int area = childRecords.First(r => r.Tag is 130 or 132 or 134).StreamOffset;
            byte[] FieldHeader(string name, byte type) => Frame(113, [..Str(name), type, ..new byte[11]]);
            byte[] parameter = Frame(122, [..FieldHeader(BatchParameter, 11), ..U16(7), ..Str("Batch code"), ..new byte[72]]);
            byte[] expression = Frame(118, [..FieldHeader("Record Selection", 8), ..U16(2),
                ..Str("customer.account_code"), 0, 0, 0, ..Str("?" + BatchParameter), 0, 0, 0,
                ..Str("{customer.account_code} = {?" + BatchParameter + "}"), ..new byte[20]]);
            byte[] selection = Frame(119, [..expression, ..new byte[4]]);
            int next = childRecords[1].StreamOffset;
            byte[] childDesign = [..title, ..childOriginal.AsSpan(next, fieldEnd - next), ..parameter,
                ..childOriginal.AsSpan(fieldEnd, area - fieldEnd), ..selection, ..childOriginal.AsSpan(area)];

            var child = root.CreateStorage("Subdocument 7");
            child.CreationTime = child.ModifiedTime = DateTime.FromFileTimeUtc(0);
            using var childContents = child.CreateStream("Contents");
            childContents.Write(ContentsCodec.Encode(childDesign, childEnvelope));
        }
        return file.ToArray();
    }
}

public sealed class EmbeddedGroupDrawingTests
{
    private const int Guide = 0xC000A0, FrameColor = 0x1870B8;
    private const string BatchParameter = ControlTests.BatchParameter;
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    // In SP40 SapGroupedSub each linked placement has one matching row.
    // Its first detail begins 13 pt below the guide's top, the footer 25 pt below.
    [Theory]
    [InlineData("Line", 4, 180, 34)]
    [InlineData("Box", 4, 180, 34)]
    [InlineData("Line", 3, 200, 23)]
    // No measured box from a linked header to Details. Keep its local height.
    [InlineData("Box", 3, 200, 8)]
    public async Task LinkedHeaderDrawingsInEachCountedChild(string kind, int end, int bottom, int span)
    {
        var doc = ReportDocument.Open(Fixture("LinkedCountedChild.rpt"));
        doc = ReportDocument.Open(doc.InsertControl(new("/1", 2, kind, "Marker", new(6600, 40, kind == "Box" ? 480 : 0, 140))));
        var shape = doc.Layout.Subreports.Single().Layout.Sections[2].Objects.Single(o => o.Name == "Marker");
        var report = doc.SetDrawingDestination(new(shape.Id, end, bottom));
        using var input = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var rows = input.RootElement.GetProperty("rows");
        var data = JsonSerializer.SerializeToElement(new
        {
            rows,
            subreports = new Dictionary<string, JsonElement> { ["/1"] = rows }
        });
        var print = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        AssertNoAnnotations(pdf);
        var page = Assert.Single(pdf.GetPages());
        var sides = VerticalPaths(page, 0).Where(p => Math.Abs(p.Left - 366) < 1).OrderByDescending(p => p.Top).ToArray();
        Assert.Equal(3, sides.Length);
        for (int i = 0; i < sides.Length; i++)
        {
            // A one-point box may be inset half a point on both sides.
            double y = 150.1 + 179 * i;
            double inset = kind == "Box" ? .5 : 0;
            Assert.InRange(page.Height - sides[i].Top, y - .1, y + inset + .1);
            Assert.InRange(page.Height - sides[i].Bottom, y + span - inset - .1, y + span + .1);
        }
    }

    private static byte[] LinkedFooterRules()
    {
        var file = Fixture("LinkedCountedChild.rpt");
        foreach (var (index, left) in new[] { (5, 1000), (6, 3000) })
        {
            var doc = ReportDocument.Open(file);
            doc = ReportDocument.Open(doc.InsertControl(new("/1", index, "Line", "Rule" + index, new(left, 100, 1000, 0))));
            var name = "Through" + index;
            doc = ReportDocument.Open(doc.InsertControl(new("/1", 2, "Line", name, new(index * 1000, 40, 0, 60))));
            var line = doc.Layout.Subreports.Single().Layout.Sections[2].Objects.Single(o => o.Name == name);
            file = doc.SetDrawingDestination(new(line.Id, index, 100));
        }
        return file;
    }

    // The report footer and former page footer in SP40 SapSubFooters each
    // have a horizontal rule at 5 pt. The group guides reach that offset
    // independently in all three invocations of the linked child.
    [Fact]
    public async Task LinkedGroupLinesMeetTheRuleInEachChildFooter()
    {
        var file = LinkedFooterRules();
        using var input = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var rows = input.RootElement.GetProperty("rows");
        var print = await PrintedReport.RenderAsync(file, JsonSerializer.SerializeToElement(new
        {
            rows, subreports = new Dictionary<string, JsonElement> { ["/1"] = rows }
        }));
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        AssertNoAnnotations(pdf);
        var page = Assert.Single(pdf.GetPages());
        Assert.Equal(3, page.GetWords().Count(w => w.Text == "FooterAnchor"));
        var paths = Paths(page, 0);
        foreach (var (left, guide, y) in new[] { (86, 286, 191.1), (186, 336, 221.1) })
        {
            var strokes = paths.Where(p => Math.Abs(p.Left - left) < 1 && Near(p.Width, 50)).OrderByDescending(p => p.Top).ToArray();
            var lines = VerticalPaths(page, 0).Where(p => Math.Abs(p.Left - guide) < 1).OrderByDescending(p => p.Top).ToArray();
            Assert.Equal(3, strokes.Length);
            Assert.Equal(3, lines.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                Assert.InRange(page.Height - strokes[i].Top, y + i * 179 - .1, y + i * 179 + .6);
                Assert.Equal(150.1 + i * 179, page.Height - lines[i].Top, 1);
                Assert.Equal(y + i * 179, page.Height - lines[i].Bottom, 1);
            }
        }
    }

    [Fact]
    public async Task MultipleGroupStartsInOneChildKeepTheirLocalHeight()
    {
        // There is no measured destination when two groups share one child footer.
        static Dictionary<string, string> Lot(string tier) => new()
        {
            ["customer.account_code"] = "A01", ["customer.name"] = "Sample", ["customer.tier"] = tier
        };
        var print = await PrintedReport.RenderAsync(LinkedFooterRules(), JsonSerializer.SerializeToElement(new
        {
            rows = new[] { Lot("Parent") },
            subreports = new Dictionary<string, object> { ["/1"] = new[] { Lot("First"), Lot("Second") } }
        }));
        using var pdf = PdfDocument.Open(print.Pdf);
        AssertNoAnnotations(pdf);
        var page = Assert.Single(pdf.GetPages());
        foreach (int x in new[] { 286, 336 })
        {
            var guides = VerticalPaths(page, 0).Where(p => Math.Abs(p.Left - x) < 1).ToArray();
            Assert.Equal(2, guides.Length);
            Assert.All(guides, g => Assert.Equal(3, g.Height, 1));
        }
    }

    [Fact]
    public async Task NativeFixtureEditsSharedChildAndPrintsExtendedDrawingsInBothUnequalPlacements()
    {
        byte[] sample = Fixture("EmbeddedGroupDrawings.rpt");
        Assert.Equal(ControlTests.CreateEmbeddedGroupDrawingsSample(), sample);

        var native = ReportDocument.Open(sample);
        var child = Assert.Single(native.Layout.Subreports);
        var guide = Assert.Single(child.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "GroupGuide");
        var frame = Assert.Single(child.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "GroupFrame");
        var narrow = Assert.Single(native.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "NarrowGroups");
        Assert.Equal(4600, Assert.Single(native.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "WideGroups").Bounds.Width);
        Assert.Equal(3600, narrow.Bounds.Width);

        byte[] edited = native.SaveDesign(new DesignChanges
        {
            Bounds =
            {
                [guide.Id] = guide.Bounds with { Left = guide.Bounds.Left + 60 },
                [frame.Id] = frame.Bounds with { Left = frame.Bounds.Left + 60 },
                [narrow.Id] = narrow.Bounds with { Left = narrow.Bounds.Left + 60 }
            }
        });

        var reopened = ReportDocument.Open(edited);
        var reopenedChild = Assert.Single(reopened.Layout.Subreports);
        var savedGuide = Assert.Single(reopenedChild.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "GroupGuide");
        var savedFrame = Assert.Single(reopenedChild.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "GroupFrame");
        var savedNarrow = Assert.Single(reopened.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "NarrowGroups");
        Assert.Equal(780, savedGuide.Bounds.Left);
        Assert.Equal(1140, savedFrame.Bounds.Left);
        Assert.Equal(5060, savedNarrow.Bounds.Left);
        Assert.Equal(180, savedGuide.Stroke!.EndBottom);
        Assert.Equal(180, savedFrame.Stroke!.EndBottom);

        using var dataDoc = JsonDocument.Parse(Fixture("EmbeddedGroupDrawings.json"));
        var printed = await PrintedReport.RenderAsync(edited, dataDoc.RootElement);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertNoAnnotations(pdf);

        // Use the same print pipeline on both designs, including the child report's Basic formulas.
        var withoutGuide = ReportDocument.Open(reopened.DeleteControl(savedGuide.Id));
        var remainingFrame = withoutGuide.Layout.Subreports.Single().Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupFrame");
        var withoutShapes = withoutGuide.DeleteControl(remainingFrame.Id);
        using var baseline = PdfDocument.Open((await PrintedReport.RenderAsync(withoutShapes, dataDoc.RootElement)).Pdf);
        AssertIdenticalGlyphs(baseline, pdf);

        // Two parent rows match batch A (2 placements x 2 groups = 8 extended guides).
        // The third parent row matches zero child rows and retains its 2 fallback 3pt guides.
        var guides = VerticalPaths(page, Guide);
        Assert.Equal(10, guides.Length);
        Assert.Equal(4, guides.Count(g => Near(g.Height, 34)));
        Assert.Equal(4, guides.Count(g => Near(g.Height, 46)));
        Assert.Equal(2, guides.Count(g => Near(g.Height, 3)));

        // Left placement: page margin 36pt + placement 0pt + guide 39pt + 0.5pt stroke = 75.5pt.
        // Right placement: page margin 36pt + placement 253pt + guide 39pt + 0.5pt stroke = 328.5pt.
        Assert.Equal(5, guides.Count(g => Near(g.Left, 75.5)));
        Assert.Equal(5, guides.Count(g => Near(g.Left, 328.5)));
        AssertFramesMatchGuides(page, guides, offsetFromGuide: 18, frameWidth: 24);
    }

    [Theory]
    // The child's GroupGuide has kind word 1 and ends in the group footer. SP40 prints such a
    // line with no length (PR #141, Known difference (c)); RptStudio keeps main's print. In a
    // placement split over pages main keeps the guide at its local 3pt, so this print does too,
    // also where a group fits on one page. GroupFrame still draws its pieces. Main's print:
    // the repository sweep of R-006 round 5 (EmbeddedGroupDrawings main1-sub120 and main3-sub60).
    [InlineData(1, 120, 3)]
    [InlineData(3, 60, 4)]
    public async Task AGuideSapPrintsWithNoLengthKeepsMainsSizeInASplitPlacement(int parentRows, int childRows, int pages)
    {
        using var dataDoc = JsonDocument.Parse(Fixture("EmbeddedGroupDrawings.json"));
        var data = System.Text.Json.Nodes.JsonNode.Parse(dataDoc.RootElement.GetRawText())!.AsObject();
        static System.Text.Json.Nodes.JsonArray Cycle(System.Text.Json.Nodes.JsonArray rows, int count) =>
            new(Enumerable.Range(0, count).Select(i => rows[i % rows.Count]!.DeepClone()).ToArray());
        data["rows"] = Cycle(data["rows"]!.AsArray(), parentRows);
        foreach (var name in data["subreports"]!.AsObject().Select(p => p.Key).ToArray())
            data["subreports"]![name] = Cycle(data["subreports"]![name]!.AsArray(), childRows);
        using var rows = JsonDocument.Parse(data.ToJsonString());

        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(Fixture("EmbeddedGroupDrawings.rpt"), rows.RootElement)).Pdf);
        Assert.Equal(pages, pdf.NumberOfPages);
        var guides = pdf.GetPages().SelectMany(p => VerticalPaths(p, Guide)).ToArray();
        Assert.NotEmpty(guides);
        Assert.All(guides, g => Assert.True(Near(g.Height, 3), $"guide at {g.Left}, {g.Bottom} is {g.Height}pt"));
        Assert.Contains(pdf.GetPages().SelectMany(p => VerticalPaths(p, FrameColor)), f => f.Height > 100);
    }

    [Theory]
    // The same word-1 GroupGuide, in the unedited fixture with its own rows: every placement prints
    // on one page, where main draws the guide to its footer. With NarrowGroups at its own 3600 twips
    // the narrow placement prints its group footer as a band; at 1700 twips as one cell. Main's
    // print of both: the guides at x 72 and x 322 are 34pt and 46pt for the two parent rows that
    // match child rows, and the third parent row, which matches none, keeps the local 3pt (main
    // 88656d1: review of 7c674a5, tests-docs-licensing/probe2-out.txt). Main dbcd049 prints the same
    // guides, the second row 30pt and the third 60pt lower: #142 ends each placement below its
    // child's blank 30pt report footer. GroupFrame runs beside them.
    [InlineData(3600)]
    [InlineData(1700)]
    public async Task AGuideSapPrintsWithNoLengthKeepsMainsPrintInAPlacementOnOnePage(int narrowWidth)
    {
        byte[] report = Fixture("EmbeddedGroupDrawings.rpt");
        if (narrowWidth != 3600)
        {
            var doc = ReportDocument.Open(report);
            var narrow = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "NarrowGroups");
            report = doc.SaveDesign(new DesignChanges { Bounds = { [narrow.Id] = narrow.Bounds with { Width = narrowWidth } } });
        }
        using var rows = JsonDocument.Parse(Fixture("EmbeddedGroupDrawings.json"));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, rows.RootElement)).Pdf);
        var page = Assert.Single(pdf.GetPages());
        (double Top, double Bottom)[] pieces = [(146.1, 180.1), (188.1, 234.1), (334.1, 368.1), (376.1, 422.1), (522.1, 525.1)];
        foreach (double x in new[] { 72.5, 322.5 })
        {
            var guides = VerticalPaths(page, Guide).Where(g => Near(g.Left, x))
                .Select(g => (Top: page.Height - g.Top, Bottom: page.Height - g.Bottom)).OrderBy(g => g.Top).ToArray();
            Assert.Equal(pieces.Length, guides.Length);
            foreach (var (guide, piece) in guides.Zip(pieces))
                Assert.True(Near(guide.Top, piece.Top) && Near(guide.Bottom, piece.Bottom), $"guide at x {x}: {guide} instead of {piece}");
        }
        AssertFramesMatchGuides(page, VerticalPaths(page, Guide), offsetFromGuide: 18, frameWidth: 24);
    }

    [Fact]
    public async Task ManyParentRowsAcrossMultiplePagesExtendAllThirtySixGroupsWithoutShiftingGlyphs()
    {
        var (parent, overrides) = BuildSynthetic(parentCount: 9, repeatForB: 1, sharedName: false);
        var plain = StripChildShapes(parent);
        using var actual = PdfDocument.Open((await ModelPrinter.RenderAsync(parent, overrides, new HashSet<string>())).Pdf);
        using var expected = PdfDocument.Open((await ModelPrinter.RenderAsync(plain, overrides, new HashSet<string>())).Pdf);

        // Each placement ends below its child's blank report footer, as Crystal prints it
        // (SAP cases ChildReportFooter and InvTwoSplit).
        Assert.Equal(3, actual.NumberOfPages);
        AssertNoAnnotations(actual);
        AssertIdenticalGlyphs(expected, actual);

        var guides = actual.GetPages().SelectMany(p => VerticalPaths(p, Guide)).ToArray();
        Assert.Equal(36, guides.Length);
        Assert.Equal(18, guides.Count(g => Near(g.Height, 34)));
        Assert.Equal(18, guides.Count(g => Near(g.Height, 46)));
        foreach (var page in actual.GetPages())
            AssertFramesMatchGuides(page, VerticalPaths(page, Guide), offsetFromGuide: 18, frameWidth: 24);
    }

    [Theory]
    // The child's group footer holds its sum, or nothing. The wide placement prints the footer
    // as a band of positioned objects. The narrow ones print it as one cell: a cell that holds
    // the sum gets a styleless band around its text box, which marks where the footer prints;
    // an empty cell marks it itself. SP40 probe NarrowSum (R-006 round 4, a 1700-twip placement
    // of GroupDrawingsSpan.rpt's layout whose one-cell footer prints the sum) draws GroupFrame
    // to its footers: 34pt for a group of one row and 46pt for two, as here. This child is
    // GroupDrawings.rpt, whose guide SAP prints as a point (R-019); the 34pt and 46pt guides
    // are RptStudio's own reading of it, as on main.
    [InlineData(true)]
    [InlineData(false)]
    public async Task CollidingPlacementNamesAndNarrowClippedWidthsExtendOnlySurvivingShapes(bool footerPrintsASum)
    {
        var parent = ReadModel(Fixture("BasicSyntax.rpt"));
        var child = MakeLinkedChild();
        if (!footerPrintsASum) child.Sections.Single(s => s.Type == SectionType.GroupFooter).Objects.Clear();
        parent.Sections.Clear();
        var band = new Section { Type = SectionType.Details, HeightTwips = 1200 };
        parent.Sections.Add(band);

        // By-Map (5200 twips): full guide + full 24pt frame.
        // By_Map (1400 twips, collides with By-Map): full guide + clipped 16pt frame (1400 - 1080 = 320 twips).
        // By.Map (1000 twips, also collides): guide survives, frame at Left=1080 is clipped away.
        foreach (var (name, left, width) in new[] { ("By-Map", 0, 5200), ("By_Map", 5400, 1400), ("By.Map", 7000, 1000) })
        {
            var sub = new SubreportObject { Name = name, SubreportName = name, Report = child, Bounds = new(left, 0, width, 1200) };
            sub.Links.Add(BatchParameter, "customer.account_code");
            band.Objects.Add(sub);
        }

        var (parentData, childData) = BuildDatasets(child, parentCount: 2, repeatForB: 1);
        var overrides = new RuntimeOverrides { Data = parentData };
        foreach (var name in new[] { "By-Map", "By_Map", "By.Map" }) overrides.SubreportData[name] = childData;

        using var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(parent, overrides, new HashSet<string>())).Pdf);
        using var expected = PdfDocument.Open((await ModelPrinter.RenderAsync(StripChildShapes(parent), overrides, new HashSet<string>())).Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertNoAnnotations(pdf);
        // The band around a footer's text box moves no letter.
        AssertIdenticalGlyphs(expected, pdf);

        // 2 parent rows x 3 placements x 2 groups = 12 guides (6 x 34pt, 6 x 46pt).
        var guides = VerticalPaths(page, Guide);
        Assert.Equal(12, guides.Length);
        Assert.Equal(6, guides.Count(g => Near(g.Height, 34)));
        Assert.Equal(6, guides.Count(g => Near(g.Height, 46)));

        // By-Map: 4 full 24pt-wide frames; By_Map: 4 clipped 16pt-wide frames; By.Map: 0 frames.
        var wideGuides = guides.Where(g => g.Left < 100).ToArray();
        var clippedGuides = guides.Where(g => g.Left > 200 && g.Left < 360).ToArray();
        var guideOnly = guides.Where(g => g.Left > 360).ToArray();
        Assert.Equal(4, wideGuides.Length);
        Assert.Equal(4, clippedGuides.Length);
        Assert.Equal(4, guideOnly.Length);
        AssertFramesMatchGuides(page, wideGuides, offsetFromGuide: 18, frameWidth: 24);
        AssertFramesMatchGuides(page, clippedGuides, offsetFromGuide: 18, frameWidth: 16);
        Assert.DoesNotContain(Paths(page, FrameColor), p => p.Left > 380);
    }

    [Fact]
    public async Task SplitPlacementDrawsAPieceOnEveryPageItsGroupsReach()
    {
        var (parent, overrides) = BuildSynthetic(parentCount: 3, repeatForB: 50, sharedName: false);
        var plain = StripChildShapes(parent);
        using var actual = PdfDocument.Open((await ModelPrinter.RenderAsync(parent, overrides, new HashSet<string>())).Pdf);
        using var expected = PdfDocument.Open((await ModelPrinter.RenderAsync(plain, overrides, new HashSet<string>())).Pdf);

        Assert.Equal(7, actual.NumberOfPages);
        AssertNoAnnotations(actual);
        AssertIdenticalGlyphs(expected, actual);

        // Rows 1-2 fit on page 1: each of the 8 guides ends at its own group footer. Row 3's
        // Left placement prints on pages 2-4 and its Right placement on pages 4-7. A group
        // continued over a page break draws to the bottom of the placement's piece on that page
        // and starts below the child's repeated page header on the next. Page 1 of SAP case
        // Subreport shows the first rule only. The continuation below the child's repeated
        // header rows is RptStudio's own rule. SAP never printed this report, so these
        // positions are RptStudio's own layout. Each finished placement ends below its child's
        // blank 30pt report footer, as Crystal prints it (SAP cases ChildReportFooter and
        // InvTwoSplit): row 2 starts 30pt lower, and so does row 3's Right placement on page 4.
        string[] pieces =
        [
            "72.5:84.1-118.1 72.5:126.1-172.1 72.5:257.1-291.1 72.5:299.1-345.1 342.5:84.1-118.1 342.5:126.1-172.1 342.5:257.1-291.1 342.5:299.1-345.1",
            "72.5:84.1-706.1 72.5:714.1-799.1",
            "72.5:52.1-796.1",
            "72.5:52.1-445.1 342.5:530.1-795.1",
            "342.5:52.1-409.1 342.5:417.1-802.1",
            "342.5:52.1-796.1",
            "342.5:52.1-145.1",
        ];
        foreach (var page in actual.GetPages())
        {
            var guides = VerticalPaths(page, Guide);
            Assert.Equal(pieces[page.Number - 1], string.Join(" ", guides
                .Select(g => (g.Left, Top: page.Height - g.Top, Bottom: page.Height - g.Bottom))
                .OrderBy(g => g.Left).ThenBy(g => g.Top)
                .Select(g => FormattableString.Invariant($"{g.Left:0.#}:{g.Top:0.0}-{g.Bottom:0.0}"))));
            // Every frame piece is closed and runs beside its guide piece.
            AssertFramesMatchGuides(page, guides, offsetFromGuide: 18, frameWidth: 24);
            Assert.Equal(guides.Length * 2, VerticalPaths(page, FrameColor).Length);
        }
    }

    [Fact]
    public async Task SuppressionOnChildShapeParentPlacementAndChildDetailsRespectsActualPrintedFooters()
    {
        // 1. Suppress GroupGuide only for Key group inside child.
        var (parent1, overrides1) = BuildSynthetic(parentCount: 2, repeatForB: 1, sharedName: false);
        var child1 = parent1.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().First().Report!;
        child1.Sections.Single(s => s.Type == SectionType.GroupHeader).Objects.OfType<LineObject>().Single().SuppressFormula = "{customer.tier} = \"Key\"";
        using (var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(parent1, overrides1, new HashSet<string>())).Pdf))
        {
            var page = Assert.Single(pdf.GetPages());
            var guides = VerticalPaths(page, Guide);
            Assert.Equal(4, guides.Length);
            Assert.All(guides, g => Assert.True(Near(g.Height, 46)));
            // All 8 frames (4 x 34pt for Key, 4 x 46pt for Strategic) still extend, stroked 0.5pt inside top and bottom.
            var frameSides = VerticalPaths(page, FrameColor);
            Assert.Equal(8, frameSides.Count(s => Near(s.Height, 33)));
            Assert.Equal(8, frameSides.Count(s => Near(s.Height, 45)));
        }

        // 2. Suppress the Right placement when parent account_code = "B".
        var (parent2, overrides2) = BuildSynthetic(parentCount: 3, repeatForB: 1, sharedName: false);
        parent2.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Single(s => s.Name == "Right").SuppressFormula = "{customer.account_code} = \"B\"";
        using (var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(parent2, overrides2, new HashSet<string>())).Pdf))
        {
            var page = Assert.Single(pdf.GetPages());
            // 3 rows for Left (6 groups) + 2 rows for Right (4 groups) = 10 guides.
            var guides = VerticalPaths(page, Guide);
            Assert.Equal(10, guides.Length);
            Assert.Equal(5, guides.Count(g => Near(g.Height, 34)));
            Assert.Equal(5, guides.Count(g => Near(g.Height, 46)));
        }

        // 3. Suppress one Strategic detail row inside the child so Strategic shrinks from 46pt to 34pt.
        var (parent3, overrides3) = BuildSynthetic(parentCount: 2, repeatForB: 1, sharedName: false);
        var child3 = parent3.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().First().Report!;
        int detailIndex = child3.Sections.FindIndex(s => s.Type == SectionType.Details);
        var detail = child3.Sections[detailIndex];
        child3.Sections[detailIndex] = new Section
        {
            Type = detail.Type, HeightTwips = detail.HeightTwips, Objects = detail.Objects,
            SuppressFormula = "{customer.name} = \"A-Alpha\""
        };
        using (var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(parent3, overrides3, new HashSet<string>())).Pdf))
        {
            var page = Assert.Single(pdf.GetPages());
            var guides = VerticalPaths(page, Guide);
            Assert.Equal(8, guides.Length);
            Assert.All(guides, g => Assert.True(Near(g.Height, 34)));
        }
    }

    [Fact]
    public async Task ZeroParentRowsAndZeroChildRowsPreserveFallbackWithoutLeakingAnnotations()
    {
        // Zero parent rows exercises the parent's NoRows pass where the tracking parameter is unsupplied.
        var (emptyParent, emptyOverrides) = BuildSynthetic(parentCount: 0, repeatForB: 1, sharedName: false);
        var emptyPlain = StripChildShapes(emptyParent);
        using (var actual = PdfDocument.Open((await ModelPrinter.RenderAsync(emptyParent, emptyOverrides, new HashSet<string>())).Pdf))
        using (var expected = PdfDocument.Open((await ModelPrinter.RenderAsync(emptyPlain, emptyOverrides, new HashSet<string>())).Pdf))
        {
            AssertNoAnnotations(actual);
            AssertIdenticalGlyphs(expected, actual);
            Assert.All(actual.GetPages().SelectMany(p => VerticalPaths(p, Guide)), g => Assert.True(Near(g.Height, 3)));
        }

        // Parent rows present, but zero child rows supplied.
        var (parent, overrides) = BuildSynthetic(parentCount: 2, repeatForB: 1, sharedName: false);
        var noChildData = new RuntimeOverrides { Data = overrides.Data };
        using (var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(parent, noChildData, new HashSet<string>())).Pdf))
        {
            AssertNoAnnotations(pdf);
            Assert.All(pdf.GetPages().SelectMany(p => VerticalPaths(p, Guide)), g => Assert.True(Near(g.Height, 3)));
        }
    }

    [Fact]
    public async Task FractionalFooterCoordinatesInsideEmbeddedSubreportExtendEveryGroup()
    {
        var (parent, overrides) = BuildSynthetic(parentCount: 2, repeatForB: 1, sharedName: false);
        var child = parent.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().First().Report!;
        var footer = child.Sections.Single(s => s.Type == SectionType.GroupFooter);
        footer.HeightTwips = 313;
        var guide = child.Sections.Single(s => s.Type == SectionType.GroupHeader).Objects.OfType<LineObject>().Single(o => o.EndSection == footer);
        guide.EndBottomTwips = footer.HeightTwips;

        using var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(parent, overrides, new HashSet<string>())).Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertNoAnnotations(pdf);

        // Guide runs to the bottom of the 15.65pt footer (34 + 6.65 = 40.65pt for 1 row; 46 + 6.65 = 52.65pt for 2 rows).
        var guides = VerticalPaths(page, Guide);
        Assert.Equal(8, guides.Length);
        Assert.Equal(4, guides.Count(g => g.Height is >= 40.55 and <= 40.75));
        Assert.Equal(4, guides.Count(g => g.Height is >= 52.55 and <= 52.75));
    }

    [Fact]
    public async Task FilledBoxInsideEmbeddedSubreportPaintsBehindChildGroupAndDetailText()
    {
        var (parent, overrides) = BuildSynthetic(parentCount: 2, repeatForB: 1, sharedName: false);
        var placements = parent.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().ToArray();
        placements[0].Bounds = placements[0].Bounds with { Width = 4600 };
        var child = placements[0].Report!;
        var box = child.Sections.Single(s => s.Type == SectionType.GroupHeader).Objects.OfType<BoxObject>().Single(o => o.EndSection != null);
        box.Bounds = box.Bounds with { Left = 0, Width = 2000, Top = 0 };
        box.Format = box.Format with { BackColor = "#FFF2A6" };

        var printed = await ModelPrinter.RenderAsync(parent, overrides, new HashSet<string>());
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertNoAnnotations(pdf);

        var fills = page.Paths
            .Where(p => p.IsFilled && p.FillColor != null && ColorMatches(p.FillColor.ToRGBValues(), 0xfff2a6))
            .Select(p => p.GetBoundingRectangle()!.Value)
            .ToArray();
        Assert.Equal(8, fills.Length);
        Assert.Equal(4, fills.Count(f => Near(f.Height, 36)));
        Assert.Equal(4, fills.Count(f => Near(f.Height, 48)));

        using var raster = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, 1).Image);
        double scale = raster.Height / page.Height;
        foreach (string text in new[] { "Key", "A-Birch", "Strategic", "A-Alpha", "A-Cedar" })
        {
            var words = page.GetWords().Where(w => w.Text == text
                && fills.Any(f => w.BoundingBox.Left >= f.Left - 1 && w.BoundingBox.Right <= f.Right + 1
                    && w.BoundingBox.Bottom >= f.Bottom - 1 && w.BoundingBox.Top <= f.Top + 1)).ToArray();
            Assert.Equal(4, words.Length);
            foreach (var word in words)
            {
                var bounds = word.BoundingBox;
                int foreground = 0, background = 0;
                for (int y = (int)((page.Height - bounds.Top) * scale); y < (int)((page.Height - bounds.Bottom) * scale); y++)
                    for (int x = (int)(bounds.Left * scale); x < (int)(bounds.Right * scale); x++)
                    {
                        var pixel = raster.GetPixel(x, y);
                        if (pixel.Red < 96 && pixel.Green < 96 && pixel.Blue < 96) foreground++;
                        if (pixel.Red == 255 && pixel.Green == 242 && pixel.Blue == 166) background++;
                    }
                Assert.True(foreground > 8 && background > 8, $"Expected visible {text} over the embedded yellow fill.");
            }
        }
    }

    [Fact]
    public async Task UnlinkedChildWithoutParametersAndGroupedParentExtendMainAndChildDrawingsTogether()
    {
        // Parent is GroupDrawings.rpt (has its own outer group + main-report group drawings),
        // with an unlinked child (NO ParameterField at all) placed in parent's Details section.
        var parent = ReadModel(Fixture("GroupDrawings.rpt"));
        var child = ReadModel(Fixture("GroupDrawings.rpt"));
        var parentDetails = parent.Sections.Single(s => s.Type == SectionType.Details);
        parentDetails.HeightTwips = 1400;
        parentDetails.Objects.Add(new SubreportObject
        {
            Name = "UnlinkedChild", SubreportName = "UnlinkedChild", Report = child,
            Bounds = new(2400, 220, 4800, 1100)
        });

        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var table = PrintData.Read(rows.RootElement, child).Data!;
        var overrides = new RuntimeOverrides { Data = table };
        overrides.SubreportData["UnlinkedChild"] = table;

        using var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(parent, overrides, new HashSet<string>())).Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertNoAnnotations(pdf);

        var guides = VerticalPaths(page, Guide);
        // Main report has 2 outer groups (at x=72.5pt, much taller because each parent detail row holds the child).
        var mainGuides = guides.Where(g => Near(g.Left, 72.5)).ToArray();
        Assert.Equal(2, mainGuides.Length);
        Assert.All(mainGuides, g => Assert.True(g.Height > 100, $"Expected extended main guide, observed {g.Height:F2}pt."));

        // 3 parent detail rows x 2 child groups = 6 embedded child guides (3 x 34pt, 3 x 46pt).
        var childGuides = guides.Where(g => g.Left > 120).ToArray();
        Assert.Equal(6, childGuides.Length);
        Assert.Equal(3, childGuides.Count(g => Near(g.Height, 34)));
        Assert.Equal(3, childGuides.Count(g => Near(g.Height, 46)));
    }

    [Fact]
    public async Task AChildWithTwoGroupLevelsContinuesBothLevelsInItsPlacement()
    {
        // GroupDrawingsNested.rpt as the subreport of one parent row: Key's inner groups of 50,
        // 50 and 30 rows and Strategic's one of 3 run over the placement's pages. The pieces
        // follow the rule SAP case Nested shows for a main report; SAP never printed this
        // report, so the positions are RptStudio's own layout.
        var child = ReadModel(Fixture("GroupDrawingsNested.rpt"));
        var parent = ReadModel(Fixture("BasicSyntax.rpt"));
        parent.Sections.Clear();
        var band = new Section { Type = SectionType.Details, HeightTwips = 1200 };
        band.Objects.Add(new SubreportObject { Name = "Nested", SubreportName = "Nested", Report = child, Bounds = new(0, 0, 10400, 1200) });
        parent.Sections.Add(band);
        var rows = JsonSerializer.SerializeToElement(Enumerable.Range(0, 133).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = i < 130 ? $"K{i + 1:000}" : $"S{i - 129:000}",
            ["customer.account_code"] = i < 50 ? "K1" : i < 100 ? "K2" : i < 130 ? "K3" : "K1",
            ["customer.tier"] = i < 130 ? "Key" : "Strategic",
            ["customer.credit_limit"] = 10 + i,
        }));
        var table = PrintData.Read(rows, child).Data!;
        var one = table.Clone();
        one.ImportRow(table.Rows[0]);
        var overrides = new RuntimeOverrides { Data = one };
        overrides.SubreportData["Nested"] = table;

        using var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(parent, overrides, new HashSet<string>())).Pdf);
        AssertNoAnnotations(pdf);
        string Pieces(Page page, int rgb) => string.Join(" ", VerticalPaths(page, rgb)
            .Select(g => (g.Left, Top: page.Height - g.Top, Bottom: page.Height - g.Bottom))
            .OrderBy(g => g.Left).ThenBy(g => g.Top)
            .Select(g => FormattableString.Invariant($"{g.Left:0.#}:{g.Top:0.0}-{g.Bottom:0.0}")));
        // Outer guide | inner guide | outer frame | inner frame. Each page continues below the
        // child's header rows (35.1 + 17pt); the inner groups end and start on their own.
        Assert.Equal(new[]
        {
            "72.5:84.1-794.6 | 288.5:99.1-718.6 288.5:724.1-794.6 | 90.5:84.6-794.1 113.5:84.6-794.1 | 306.5:99.6-718.1 306.5:724.6-794.1 329.5:99.6-718.1 329.5:724.6-794.1",
            "72.5:52.1-797.1 | 288.5:52.1-601.1 288.5:606.6-797.1 | 90.5:52.6-796.6 113.5:52.6-796.6 | 306.5:52.6-600.6 306.5:607.1-796.6 329.5:52.6-600.6 329.5:607.1-796.6",
            "72.5:52.1-253.6 72.5:261.6-344.6 | 288.5:52.1-241.1 288.5:276.6-332.1 | 90.5:52.6-253.1 90.5:262.1-344.1 113.5:52.6-253.1 113.5:262.1-344.1 | 306.5:52.6-240.6 306.5:277.1-331.6 329.5:52.6-240.6 329.5:277.1-331.6",
        }, pdf.GetPages().Select(p => string.Join(" | ", new[] { Guide, 0xE00000, FrameColor, 0x606060 }.Select(rgb => Pieces(p, rgb)))).ToArray());
    }

    [Fact]
    public async Task DeeperNestedGrandchildRetainsLocalFallbackGeometry()
    {
        var grandchild = ReadModel(Fixture("GroupDrawings.rpt"));
        var child = ReadModel(Fixture("BasicSyntax.rpt"));
        child.Sections.Clear();
        var childDetail = new Section { Type = SectionType.Details, HeightTwips = 1200 };
        childDetail.Objects.Add(new SubreportObject
        {
            Name = "Grandchild", SubreportName = "Grandchild", Report = grandchild,
            Bounds = new(0, 0, 5200, 1200)
        });
        child.Sections.Add(childDetail);

        var parent = ReadModel(Fixture("BasicSyntax.rpt"));
        parent.Sections.Clear();
        var parentDetail = new Section { Type = SectionType.Details, HeightTwips = 1400 };
        parentDetail.Objects.Add(new SubreportObject
        {
            Name = "Middle", SubreportName = "Middle", Report = child,
            Bounds = new(0, 0, 5600, 1400)
        });
        parent.Sections.Add(parentDetail);

        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var table = PrintData.Read(rows.RootElement, grandchild).Data!;
        var oneRow = table.Clone();
        oneRow.ImportRow(table.Rows[0]);
        var overrides = new RuntimeOverrides { Data = oneRow };
        overrides.SubreportData["Middle"] = oneRow;
        overrides.SubreportData["Grandchild"] = table;

        using var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(parent, overrides, new HashSet<string>())).Pdf);
        var guides = pdf.GetPages().SelectMany(p => VerticalPaths(p, Guide)).ToArray();
        Assert.Equal(2, guides.Length);
        Assert.All(guides, g => Assert.True(Near(g.Height, 3)));
    }

    private static ReportDefinition ReadModel(byte[] bytes)
    {
        using var input = new MemoryStream(bytes);
        return RptParser.Parse(input).Report!;
    }

    private static ReportDefinition MakeLinkedChild()
    {
        var child = ReadModel(Fixture("GroupDrawings.rpt"));
        child.Fields.Add(new ParameterField { Name = BatchParameter, DataType = "String" });
        child.RecordSelectionFormula = "{customer.account_code} = {?Batch}";
        return child;
    }

    private static (DataTable ParentData, DataTable ChildData) BuildDatasets(ReportDefinition child, int parentCount, int repeatForB)
    {
        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var schema = PrintData.Read(rows.RootElement, child).Data!;
        var childData = schema.Clone();
        foreach (string key in new[] { "A", "B" })
        {
            int copies = key == "B" ? repeatForB : 1;
            for (int j = 0; j < copies; j++)
            {
                foreach (DataRow row in schema.Rows)
                {
                    childData.ImportRow(row);
                    childData.Rows[^1]["customer.account_code"] = key;
                    childData.Rows[^1]["customer.name"] = $"{key}-{row["customer.name"]}";
                }
            }
        }
        var parentData = schema.Clone();
        for (int i = 0; i < parentCount; i++)
        {
            parentData.ImportRow(schema.Rows[i % schema.Rows.Count]);
            parentData.Rows[i]["customer.account_code"] = i < 2 ? "A" : "B";
        }
        return (parentData, childData);
    }

    private static (ReportDefinition Parent, RuntimeOverrides Overrides) BuildSynthetic(int parentCount, int repeatForB, bool sharedName)
    {
        var parent = ReadModel(Fixture("BasicSyntax.rpt"));
        var child = MakeLinkedChild();
        parent.Sections.Clear();
        var band = new Section { Type = SectionType.Details, HeightTwips = 1200 };
        parent.Sections.Add(band);
        foreach (var (name, x) in new[] { ("Left", 0), ("Right", 5400) })
        {
            var sub = new SubreportObject
            {
                Name = name, SubreportName = sharedName ? "Shared" : name,
                Report = child, Bounds = new(x, 0, 5200, 1200)
            };
            sub.Links.Add(BatchParameter, "customer.account_code");
            band.Objects.Add(sub);
        }
        var (parentData, childData) = BuildDatasets(child, parentCount, repeatForB);
        var overrides = new RuntimeOverrides { Data = parentData };
        foreach (var sub in band.Objects.OfType<SubreportObject>())
            overrides.SubreportData[sub.SubreportName] = childData;
        return (parent, overrides);
    }

    private static ReportDefinition StripChildShapes(ReportDefinition source)
    {
        var copy = SubreportCompanions.Resolve(source)?.Report ?? CloneShallow(source);
        foreach (var sub in copy.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
        {
            var gh = sub.Report!.Sections.Single(s => s.Type == SectionType.GroupHeader);
            gh.Objects.RemoveAll(o => o is ShapeObject);
        }
        return copy;
    }

    private static ReportDefinition CloneShallow(ReportDefinition source)
    {
        var sections = source.Sections.Select(s => new Section
        {
            Type = s.Type, GroupLevel = s.GroupLevel, HeightTwips = s.HeightTwips,
            Suppress = s.Suppress, SuppressFormula = s.SuppressFormula, SuppressBlank = s.SuppressBlank,
            Objects = s.Objects.Select(o => o is SubreportObject sub
                ? new SubreportObject
                {
                    Name = sub.Name, SubreportName = sub.SubreportName, Bounds = sub.Bounds, Format = sub.Format,
                    SuppressOverride = sub.SuppressOverride, SuppressFormula = sub.SuppressFormula,
                    Report = new ReportDefinition
                    {
                        Page = sub.Report!.Page, DataSources = sub.Report.DataSources, TableLinks = sub.Report.TableLinks,
                        Fields = sub.Report.Fields, Groups = sub.Report.Groups, SortFields = sub.Report.SortFields,
                        RecordSelectionFormula = sub.Report.RecordSelectionFormula,
                        Sections = sub.Report.Sections.Select(cs => new Section
                        {
                            Type = cs.Type, GroupLevel = cs.GroupLevel, HeightTwips = cs.HeightTwips,
                            Suppress = cs.Suppress, SuppressFormula = cs.SuppressFormula,
                            Objects = [.. cs.Objects]
                        }).ToList()
                    }
                }
                : o).ToList()
        }).ToList();
        foreach (var (orig, dup) in source.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()
            .Zip(sections.SelectMany(s => s.Objects).OfType<SubreportObject>()))
            foreach (var link in orig.Links) dup.Links.Add(link.Key, link.Value);
        return new ReportDefinition
        {
            Page = source.Page, DataSources = source.DataSources, TableLinks = source.TableLinks,
            Fields = source.Fields, Groups = source.Groups, SortFields = source.SortFields, Sections = sections
        };
    }

    private static void AssertIdenticalGlyphs(PdfDocument expected, PdfDocument actual)
    {
        Assert.Equal(expected.NumberOfPages, actual.NumberOfPages);
        for (int p = 1; p <= expected.NumberOfPages; p++)
        {
            Assert.Equal(
                expected.GetPage(p).Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)),
                actual.GetPage(p).Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)));
        }
    }

    private static void AssertNoAnnotations(PdfDocument pdf)
    {
        foreach (var page in pdf.GetPages())
            Assert.Empty(page.GetAnnotations());
    }

    private static void AssertFramesMatchGuides(Page page, PdfRectangle[] guides, double offsetFromGuide, double frameWidth)
    {
        var edges = Paths(page, FrameColor);
        foreach (var g in guides)
        {
            // Both the 1pt guide and the 1pt frame's left edge are shifted +0.5pt right of bounds;
            // the frame's right, top and bottom edges are inset 0.5pt inside bounds.
            double top = page.Height - g.Top + 0.5;
            double bottom = page.Height - g.Bottom - 0.5;
            double left = g.Left + offsetFromGuide;
            double right = left + frameWidth - 1.0;
            foreach (double x in new[] { left, right })
                Assert.Contains(edges, p => Near(p.Left, x) && Near(p.Right, x)
                    && Near(page.Height - p.Top, top) && Near(page.Height - p.Bottom, bottom));
            foreach (double y in new[] { top, bottom })
                Assert.Contains(edges, p => Near(p.Left, left) && Near(p.Right, right)
                    && Near(page.Height - p.Top, y) && Near(page.Height - p.Bottom, y));
        }
    }

    private static PdfRectangle[] VerticalPaths(Page page, int rgb) =>
        Paths(page, rgb).Where(p => Near(p.Left, p.Right)).ToArray();

    private static PdfRectangle[] Paths(Page page, int rgb) => page.Paths
        .Where(p => p.IsStroked && p.StrokeColor != null && ColorMatches(p.StrokeColor.ToRGBValues(), rgb))
        .Select(p => p.GetBoundingRectangle()!.Value).ToArray();

    private static bool Near(double a, double b) => Math.Abs(a - b) <= 0.15;

    private static bool ColorMatches((double R, double G, double B) c, int rgb) =>
        Math.Abs(c.R * 255 - (rgb >> 16)) < 1 && Math.Abs(c.G * 255 - ((rgb >> 8) & 255)) < 1
        && Math.Abs(c.B * 255 - (rgb & 255)) < 1;
}
