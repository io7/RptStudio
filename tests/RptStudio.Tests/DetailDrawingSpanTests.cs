using System.Buffers.Binary;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

public sealed class DetailDrawingSpanTests
{
    // Give the blank report one invented column and a 12pt Details band. The group writer
    // makes the 15pt header. A caption gives the footer its 15pt height.
    private static byte[] Orchard()
    {
        var blank = ReportDocument.CreateBlank();
        using var source = RootStorage.Open(new MemoryStream(blank));
        using var projection = RootStorage.Create(new MemoryStream(), OpenMcdf.Version.V3);
        int expanded = 0, parts = 0, schema = ReportDocument.MaxFileSize, pictures = 0;
        var part = ReportDefinitionPart.Read(source, projection, "", 0, blank.Length, ref expanded, ref parts, ref schema, ref pictures);
        var details = part.WritableSections[ReportDocument.Open(blank).Layout.Sections.Single(s => s.Name == "Details").FileIndex];
        BinaryPrimitives.WriteInt32BigEndian(part.Payload.AsSpan(details.Header), 240 ^ (details.Mask * 0x01010101));
        var field = new NativeDatabaseFields.Field("orchard.lot", 0, new(new(1, "orchard", "lot", 11, 20), new(11, 20, 40), 0));
        var data = details.InsertPayload(part, new("", 2, "Field", "Lot", new(0, 0, 1800, 200)), field);
        var bytes = NativeReportFixture.ReplaceContents(blank, "", stream => ContentsCodec.Encode(data, stream));
        var grouped = ReportDocument.Open(bytes).InsertGroup(new("", "orchard.lot", "Ascending"));
        return ReportDocument.Open(grouped).InsertControl(new("", 4, "Text", "EndLot", new(0, 0, 1800, 300), "End"));
    }

    private static byte[] Draw(byte[] bytes, string name, int left, int section, int end, int bottom, bool box = false)
    {
        int top = section == 2 ? 40 : 20;
        var placed = ReportDocument.Open(bytes).InsertControl(new("", section, box ? "Box" : "Line", name,
            new(left, top, box ? 480 : 0, 160)));
        if (section == end) return placed;
        var doc = ReportDocument.Open(placed);
        return doc.SetDrawingDestination(new(doc.Layout.Sections[section].Objects.Single(o => o.Name == name).Id, end, bottom));
    }

    private static byte[] LevelLine()
    {
        var bytes = Draw(Orchard(), "Ruler", 4800, 2, 4, 40);
        // The writer uses a nonzero local height. Give this invented line the
        // dimensions in R-019 round3/sap/M3-RasStore/readback.txt (VZero).
        return SpanningDrawingRecordTests.SetTail(bytes, "Ruler", 4, 4800, 40, height: 0);
    }

    private static async Task<PdfDocument> Print(byte[] bytes, int secondLot = 2)
    {
        var rows = Enumerable.Range(0, secondLot + 1).Select(i => new Dictionary<string, string> { ["orchard.lot"] = i == 0 ? "A" : "B" });
        return PdfDocument.Open((await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(rows))).Pdf);
    }

    private static (double Top, double Bottom)[] Lines(Page page, int left, double shift = 0.5) => page.Paths
        .Where(p => p.IsStroked).Select(p => p.GetBoundingRectangle()!.Value)
        .Where(b => Math.Abs(b.Left - (12 + left / 20d + shift)) < .1 && Math.Abs(b.Width) < .1)
        .Select(b => (Math.Round(page.Height - b.Top, 2), Math.Round(page.Height - b.Bottom, 2))).Order().ToArray();

    // R-019 sap/SapAuthored/sap-shapes.txt, measured relative to VLocal's first top
    // (84.1pt). The blank report has a different margin. 1pt lines are stroked 0.5pt right
    // of bounds and 1pt boxes 0.5pt inside bounds, matching SP40.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeaderStopsInFirstDetail(bool box)
    {
        var bytes = Draw(Orchard(), "Local", 4200, 2, 2, 200);
        bytes = Draw(bytes, "Whole", 5400, 2, 4, 180);
        bytes = Draw(bytes, "First", 6600, 2, 3, 200, box);
        using var pdf = await Print(bytes);
        var page = Assert.Single(pdf.GetPages());
        var local = Lines(page, 4200);
        Assert.Equal(2, local.Length);
        double y = local[0].Top;
        Assert.Equal(new[] { (y, y + 8), (y + 42, y + 50) }, local);
        Assert.Equal(new[] { (y, y + 34), (y + 42, y + 88) }, Lines(page, 5400));
        double inset = box ? 0.5 : 0;
        Assert.Equal(new[] { (y + inset, y + 23 - inset), (y + 42 + inset, y + 65 - inset) }, Lines(page, 6600));
        if (box) Assert.Equal(Lines(page, 6600), Lines(page, 7080, shift: -0.5));
    }

    [Fact]
    public async Task FirstDetailReachesFooterOncePerGroup()
    {
        var bytes = Draw(Orchard(), "Local", 4200, 2, 2, 200);
        bytes = Draw(bytes, "Through", 6600, 3, 4, 180);
        bytes = Draw(bytes, "LocalFrame", 7200, 3, 4, 180, box: true);
        using var pdf = await Print(bytes);
        var page = Assert.Single(pdf.GetPages());
        double y = Lines(page, 4200).First().Top;
        // No SP40 measurement for a box in this direction. Keep the local edges (inset 0.5pt).
        Assert.Equal(new[] { (y + 14.5, y + 21.5), (y + 56.5, y + 63.5), (y + 68.5, y + 75.5) }, Lines(page, 7200));
        // VDetGF in sap/SapAuthored/sap-shapes.txt starts at 98.1 and 140.1
        // and ends at 118.1 and 172.1. The two-row group has one stroke.
        Assert.Equal(new[] { (y + 14, y + 34), (y + 56, y + 88) }, Lines(page, 6600));
    }

    // SP40 StudioMain and LegacyRestyledAtHead draw each word-1 guide once per
    // printed source row, including the second detail of the same group. The
    // guide in S4-main-x20 names the page footer but still stays in the header.
    [Theory]
    [InlineData(2, 3, 200)]
    [InlineData(3, 4, 180)]
    [InlineData(2, 6, 500)]
    public async Task HorizontalGuideWithEqualEndsPrintsOnePointPerSourceRow(int start, int end, int bottom)
    {
        var bytes = Draw(Orchard(), "Local", 4200, 2, 2, 200);
        bytes = Draw(bytes, "Guide", 6600, start, start, 0);
        bytes = SpanningDrawingRecordTests.SetTail(bytes, "Guide", end, 6600, bottom, word: 1);
        using var pdf = await Print(bytes);
        var page = Assert.Single(pdf.GetPages());
        double y = Lines(page, 4200).First().Top;
        var offsets = start == 2 ? new[] { 0, 42 } : new[] { 14, 56, 68 };
        Assert.Equal(offsets.Select(d => (y + d, y + d)), Lines(page, 6600));
    }

    [Fact]
    public void ZeroSizeSpanHasAnEditorEndpointAndSavesUnchanged()
    {
        var bytes = LevelLine();
        var doc = ReportDocument.Open(bytes);
        var line = Assert.Single(doc.Layout.Sections[2].Objects, o => o.Name == "Ruler");
        Assert.Equal(new ObjectBounds(4800, 40, 0, 0), line.Bounds);
        Assert.Equal((4, 40, 1), (line.Stroke!.EndSection, line.Stroke.EndBottom, line.Stroke.Style));
        Assert.Equal(bytes, doc.SaveDesign(new()));
        var caption = doc.Layout.Sections[4].Objects.Single(o => o.Name == "EndLot");
        var edited = doc.SaveDesign(new() { Labels = { [caption.Id] = "Lot closed" } });
        Assert.Equal(LineRecords(bytes), LineRecords(edited));

        static byte[] LineRecords(byte[] report)
        {
            var contents = NativeReportFixture.Payload(report);
            var records = TslvReader.ReadAll(contents);
            int start = records.Single(r => r.Tag == 170).StreamOffset;
            int end = records.FindIndex(r => r.Tag == 171);
            return contents[start..records[end + 1].StreamOffset];
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AZeroSizeLineKeepsItsOwnGroupFooterWhenAnotherGroupIsInserted(int additions)
    {
        var bytes = LevelLine();
        for (int i = 0; i < additions; i++)
            bytes = ReportDocument.Open(bytes).InsertGroup(new("", "orchard.lot", "Descending"));

        var doc = ReportDocument.Open(bytes);
        int footer = 4 + 2 * additions;
        var line = Assert.Single(doc.Layout.Sections[2].Objects, o => o.Name == "Ruler");
        Assert.Equal("Group footer 0", doc.Layout.Sections[footer].Name);
        Assert.Equal((footer, 40), (line.Stroke!.EndSection, line.Stroke.EndBottom));
        Assert.True(line.CanSetBounds);
        Assert.True(line.VerticalBoundsReadOnly);
        Assert.Equal(bytes, doc.SaveDesign(new()));

        var changed = doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Left = 5100 } } });
        var moved = Assert.Single(ReportDocument.Open(changed).Layout.Sections[2].Objects, o => o.Name == "Ruler");
        Assert.Equal(new ObjectBounds(5100, 40, 0, 0), moved.Bounds);
        Assert.Equal(line.Stroke, moved.Stroke);
    }

    [Fact]
    public void AnOuterLineEndingInTheInnerFooterIsNotAnOmittedSameGroupSpan()
    {
        var nested = ReportDocument.Open(LevelLine()).InsertGroup(new("", "orchard.lot", "Descending"));
        var differentGroup = SpanningDrawingRecordTests.SetTail(nested, "Ruler", 5, 4800, 40, height: 0);
        var doc = ReportDocument.Open(differentGroup);
        Assert.DoesNotContain(doc.Layout.Sections[2].Objects, o => o.Name == "Ruler");
        Assert.Equal(differentGroup, doc.SaveDesign(new()));
    }

    [Fact]
    public async Task ZeroSizeSpanPrintsToTheLevelFooterOffset()
    {
        using var pdf = await Print(LevelLine());
        var lines = Lines(Assert.Single(pdf.GetPages()), 4800);
        // round3/sap/M3-RasStore/sap.pdf, VZero at y84.1..111.1 and 126.1..165.1.
        Assert.Equal(2, lines.Length);
        double y = lines[0].Top;
        Assert.Equal(new[] { (y, y + 27), (y + 42, y + 81) }, lines);
    }

    [Fact]
    public async Task ZeroSizeLineFollowsTheGroupAcrossPagesWhileDetailStrokesStayLocal()
    {
        var bytes = Draw(LevelLine(), "Through", 6600, 3, 4, 180);
        bytes = Draw(bytes, "FullHeight", 5400, 2, 4, 40);
        using var pdf = await Print(bytes, secondLot: 80);
        Assert.Equal(2, pdf.NumberOfPages);
        // No SP40 measurement for a line from Details across a break.
        // The second group keeps main's 80 local strokes. The first fits.
        var strokes = pdf.GetPages().SelectMany(p => Lines(p, 6600)).ToArray();
        Assert.Equal(81, strokes.Length);
        Assert.All(strokes.Skip(1), s => Assert.Equal(8, s.Bottom - s.Top, 1));
        Assert.Equal(20, strokes[0].Bottom - strokes[0].Top, 1);
        // review-141-676fdb5/native-format-vs-sap/sap/m3-modes/head-m3__long.pdf:
        // S_VZ prints to the page footer, then from below the next page header
        // to the footer offset, like a header line with a nonzero local height.
        var first = Lines(pdf.GetPage(1), 4800);
        Assert.Equal(2, first.Length);
        Assert.Equal(27, first[0].Bottom - first[0].Top, 1);
        Assert.Single(Lines(pdf.GetPage(2), 4800));
        foreach (var page in pdf.GetPages()) Assert.Equal(Lines(page, 5400), Lines(page, 4800));
    }
}
