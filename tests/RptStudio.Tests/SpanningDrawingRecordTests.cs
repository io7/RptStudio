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
// of a drawing that ends in a later section (and a line's end at its left), and reads a drawing that
// ends in its own section from its stored right and bottom. These tests pin the records RptStudio
// writes to that form.
public sealed class SpanningDrawingRecordTests
{
    private const int Guide = 0xC000A0;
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

    [Fact]
    public void AHorizontalLineThatEndsInALaterSectionKeepsItsEndAtItsLeft()
    {
        // SP40 stores such a line with the right of its end at its left and draws it across its stored
        // width to the end bottom. Bringing the end back to the group header restores the right.
        var doc = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        doc = ReportDocument.Open(doc.InsertControl(new("", 2, "Line", "HSpan", new(4900, 100, 1000, 0))));
        var bytes = doc.SetDrawingDestination(new(Named(doc, "HSpan").Id, 4, 100));
        var stored = Drawing(bytes, "HSpan");
        Assert.Equal((0x0000, "00000100", 1000, 0, 4, 4900, 100),
            (stored.Word, stored.Edges, stored.Width, stored.Height, stored.Section, stored.Right, stored.Bottom));

        doc = ReportDocument.Open(bytes);
        var line = Named(doc, "HSpan");
        bytes = doc.SaveDesign(new() { Bounds = { [line.Id] = line.Bounds with { Left = 5000, Width = 800 } } });
        stored = Drawing(bytes, "HSpan");
        Assert.Equal((0x0000, "00000100", 800, 4, 5000, 100),
            (stored.Word, stored.Edges, stored.Width, stored.Section, stored.Right, stored.Bottom));

        doc = ReportDocument.Open(bytes);
        bytes = doc.SetDrawingDestination(new(Named(doc, "HSpan").Id, 2, 100));
        stored = Drawing(bytes, "HSpan");
        Assert.Equal((0x0001, "00000100", 800, 0, 2, 5800, 100),
            (stored.Word, stored.Edges, stored.Width, stored.Height, stored.Section, stored.Right, stored.Bottom));
        Assert.Equal(new ObjectBounds(5000, 100, 800, 0), Named(ReportDocument.Open(bytes), "HSpan").Bounds);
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
    [InlineData("GroupGuide", 720, 200, 60, 720, 40, 0, 160)]
    [InlineData("GroupGuide", 720, 20, 60, 720, 20, 0, 20)]
    [InlineData("GroupFrame", 600, 200, 60, 600, 40, 480, 160)]
    [InlineData("GroupFrame", 1560, 20, -20, 1080, 20, 480, 20)]
    public void ADrawingThatEndsInItsOwnSectionIsReadFromItsStoredRightAndBottom(string name, int right, int bottom, int storedHeight,
        int left, int top, int width, int height)
    {
        // Both drawings are placed 40 twips into the group header (section 2). SP40 reads the stored
        // right and bottom, whatever the stored height, and swaps reversed ends.
        var bytes = SetTail(Fixture("GroupDrawings.rpt"), name, 2, right, bottom, storedHeight);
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

    [Fact]
    public async Task ALineThatEndsInItsOwnSectionPrintsToItsStoredBottom()
    {
        // Stored height 60, stored bottom 200: SP40 prints the guide 160 twips (8 points) long in each group header.
        var bytes = SetTail(Fixture("GroupDrawings.rpt"), "GroupGuide", 2, 720, 200);
        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(bytes, rows.RootElement)).Pdf);
        var page = Assert.Single(pdf.GetPages());
        var guides = Paths(page, Guide).Select(p => (Math.Round(page.Height - p.Top, 1), Math.Round(page.Height - p.Bottom, 1))).Order().ToArray();
        Assert.Equal(new[] { (84.1, 92.1), (126.1, 134.1) }, guides);
        Assert.All(Paths(page, Guide), p => Assert.True(Math.Abs(p.Left - 72) <= .1 && Math.Abs(p.Right - 72) <= .1));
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

    // Rewrite a drawing's end section, right and bottom, and its stored height, keeping its stored width.
    private static byte[] SetTail(byte[] source, string name, int section, int right, int bottom, int height = 60) =>
        ReplaceContents(source, "", contents =>
        {
            var payload = ContentsCodec.Decode(contents);
            var wrapper = TslvReader.ReadAll(payload).Single(r => r.Tag is 170 or 172 &&
                r.ParseChildren()[0].ParseChildren()[0].ReadMutf8String(16, out _) == name);
            var drawing = wrapper.ParseChildren()[0];
            byte[] header = drawing.ParseChildren()[0].Data.ToArray();
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
            int at = 8 + header.Length;
            var body = NativeControlWriter.Frame(169, [..NativeControlWriter.Frame(158, header), ..NativeControlWriter.UInt16(section),
                ..NativeShapeGeometry.Coordinate(right), ..NativeShapeGeometry.Coordinate(bottom), ..drawing.Data[^2..]]);
            var frame = NativeControlWriter.Frame(wrapper.Tag, [..body, ..wrapper.Data[(8 + drawing.Data.Length)..]]);
            return ContentsCodec.Encode([..payload[..wrapper.StreamOffset], ..frame, ..payload[(wrapper.StreamOffset + 8 + wrapper.Data.Length)..]], contents);
        });

    private static PdfRectangle[] Paths(Page page, int rgb) => page.Paths
        .Where(p => p.IsStroked && p.StrokeColor != null && ColorMatches(p.StrokeColor.ToRGBValues(), rgb))
        .Select(p => p.GetBoundingRectangle()!.Value).ToArray();

    private static bool ColorMatches((double R, double G, double B) c, int rgb) =>
        Math.Abs(c.R * 255 - (rgb >> 16)) < 1 && Math.Abs(c.G * 255 - ((rgb >> 8) & 255)) < 1
        && Math.Abs(c.B * 255 - (rgb & 255)) < 1;
}
