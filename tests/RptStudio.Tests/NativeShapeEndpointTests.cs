using System.Buffers.Binary;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class NativeShapeEndpointTests
{
    private static byte[] Sample(string name = "WideShape.rpt") => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static LayoutObject Box(ReportLayout layout) => layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "ColHeadBar");

    [Theory]
    [InlineData("Line", 0, 200)]
    [InlineData("Line", 200, 0)]
    [InlineData("Box", 200, 200)]
    public void BoundsEditsKeepDrawingsVisibleAfterReopening(string kind, int width, int height)
    {
        var source = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        var original = source.InsertControl(new("", 0, kind, "Drawing", new(30, 30, 100, 100)));
        var doc = ReportDocument.Open(original);
        var drawing = doc.Layout.Sections[0].Objects.Single(o => o.Name == "Drawing");
        var point = drawing.Bounds with { Width = 0, Height = 0 };
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { Bounds = { [drawing.Id] = point } }));
        Assert.Equal(original, doc.SaveDesign(new()));

        var visible = point with { Width = width, Height = height };
        var saved = doc.SaveDesign(new() { Bounds = { [drawing.Id] = visible } });
        var reopened = ReportDocument.Open(saved).Layout.Sections[0].Objects.Single(o => o.Id == drawing.Id);
        Assert.Equal((kind, visible), (reopened.Kind, reopened.Bounds));
    }

    [Fact]
    public void MovingA50000TwipBoxPreservesItsTargetInBothModelsAndChangesOnlyTwoPositionBytes()
    {
        var original = Sample();
        var doc = ReportDocument.Open(original);
        var box = Box(doc.Layout);
        Assert.True(box.CanSetBounds);
        Assert.True(box.VerticalBoundsReadOnly);
        Assert.Equal((50000, 300, int.MaxValue, int.MaxValue), (box.Endpoint!.X, box.Endpoint.Y, box.Endpoint.MaxX, box.Endpoint.MaxY));
        Assert.Equal(50000, box.Bounds.Width);
        Assert.Equal((2, 300), (box.Stroke!.EndSection, box.Stroke.EndBottom));
        Assert.Equal("Ends in Page header (section 3), 300 twips from the top. Top and height are fixed.", box.Detail);
        var edited = doc.SaveDesign(new() { Bounds = { [box.Id] = box.Bounds with { Left = 10 } } });
        var saved = Box(ReportDocument.Open(edited).Layout);
        Assert.Equal(box.Bounds with { Left = 10 }, saved.Bounds);
        Assert.Equal(50010, saved.Endpoint!.X);
        Assert.Equal(box.Stroke, saved.Stroke);
        var before = Payload(original); var after = Payload(edited);
        Assert.Equal(before.Length, after.Length);
        var records = TslvReader.ReadAll(before);
        var wrapper = records.Single(r => r.Tag == 172);
        var name = wrapper.ParseChildren()[0].ParseChildren()[0];
        int rightLow = wrapper.StreamOffset + 16 + 8 + name.Data.Length + 2 + 3;
        int leftLow = records[records.IndexOf(wrapper) + 1].StreamOffset + 8 + 1;
        Assert.Equal(new[] { rightLow, leftLow }, Enumerable.Range(0, before.Length).Where(i => before[i] != after[i]));
        Assert.Equal(StreamBytes(original, name: "QESession"), StreamBytes(edited, name: "QESession"));
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { Bounds = { [box.Id] = box.Bounds with { Height = 280 } } }));
        var parsed = RptParser.Parse(new MemoryStream(edited));
        NativeShapeModel.ApplyForPrint(parsed, edited);
        var printed = parsed.Report!.Sections.SelectMany(s => s.Objects).OfType<BoxObject>().Single();
        Assert.Same(NativeShapeModel.PrintOrder(parsed.Report)[2], printed.EndSection);
        Assert.Equal(300, printed.EndBottomTwips);
    }

    [Theory]
    [InlineData(32767, 50000, 1, 8, 4, 4)]
    [InlineData(50000, 32767, 8, 1, 4, 4)]
    [InlineData(32768, 32767, -1, 1, 2, 4)]
    [InlineData(32767, 32768, 1, -1, 4, 2)]
    [InlineData(32768, 32768, -1, -1, 2, 2)]
    public void EachAxisCanWidenOrNarrowWithoutDisturbingTheOtherRecords(int x, int y, int dx, int dy, int xSize, int ySize)
    {
        var original = SetEndpoint(Sample(), 1, x, y);
        var doc = ReportDocument.Open(original);
        var box = Box(doc.Layout);
        Assert.True(box.CanSetBounds); Assert.False(box.VerticalBoundsReadOnly);
        var newBounds = box.Bounds with { Width = box.Bounds.Width + dx, Height = box.Bounds.Height + dy };
        var saved = doc.SaveDesign(new() { Bounds = { [box.Id] = newBounds } });
        var after = Box(ReportDocument.Open(saved).Layout);
        Assert.Equal(newBounds, after.Bounds);
        Assert.Equal((x + dx, y + dy), (after.Endpoint!.X, after.Endpoint.Y));
        var records = TslvReader.ReadAll(Payload(saved));
        var tail = DrawingTail(records.Single(r => r.Tag == 172));
        Assert.Equal(2 + xSize + ySize + 2, tail.Length);
        Assert.Equal(1, BinaryPrimitives.ReadInt16BigEndian(tail));
        Assert.Equal(xSize == 4, tail[2] >= 128); Assert.Equal(ySize == 4, tail[2 + xSize] >= 128);
        Assert.Equal(DrawingTail(TslvReader.ReadAll(Payload(original)).Single(r => r.Tag == 172))[^2..], tail[^2..]);
        var others = TslvReader.ReadAll(Payload(original)).Where(r => r.Tag != 172);
        Assert.Equal(others.Select(r => (r.Tag, Convert.ToHexString(r.Data))),
            records.Where(r => r.Tag != 172).Select(r => (r.Tag, Convert.ToHexString(r.Data))));
        var restored = ReportDocument.Open(saved).SaveDesign(new() { Bounds = { [box.Id] = box.Bounds } });
        Assert.Equal(Payload(original), Payload(restored));
    }

    [Fact]
    public void UnchangedOverlongAxisAndAmbiguousEndpointsStayUntouched()
    {
        var raw = SetEndpoint(Sample(), 1, 60, 50, forceWideX: true);
        var doc = ReportDocument.Open(raw); var box = Box(doc.Layout);
        var saved = doc.SaveDesign(new() { Bounds = { [box.Id] = box.Bounds with { Height = box.Bounds.Height + 1 } } });
        var tail = DrawingTail(TslvReader.ReadAll(Payload(saved)).Single(r => r.Tag == 172));
        Assert.Equal(new byte[] { 0x80, 0, 0, 60 }, tail[2..6]);
        var invalid = SetEndpoint(Sample(), 91, 50000, 50);
        var invalidDoc = ReportDocument.Open(invalid);
        Assert.False(Box(invalidDoc.Layout).CanSetBounds);
        Assert.Empty(invalidDoc.Layout.GroupFields);
        Assert.Equal(invalid, invalidDoc.SaveDesign(new()));
        var atLimit = ReportDocument.Open(SetEndpoint(Sample(), 1, int.MaxValue, int.MaxValue));
        var max = Box(atLimit.Layout);
        Assert.Throws<ArgumentException>(() => atLimit.SaveDesign(new() { Bounds = { [max.Id] = max.Bounds with { Left = 1 } } }));
        Assert.Throws<ArgumentException>(() => atLimit.SaveDesign(new() { Bounds = { [max.Id] = max.Bounds with { Height = max.Bounds.Height + 1 } } }));
    }

    [Fact]
    public void IdenticalWideBoxesDoNotAcquireAPlausibleButUnverifiedDestination()
    {
        // A fixed-tail decoder would read the compact right edge (3) as a section index.
        var doc = ReportDocument.Open(SetEndpoint(Sample(), 2, 3, 50000));
        var box = Box(doc.Layout);
        var bytes = doc.InsertControl(new("", 1, "Box", "SecondBox", box.Bounds));
        var duplicate = ReportDocument.Open(bytes);
        var boxes = duplicate.Layout.Sections[1].Objects.Where(o => o.Kind == "Box").ToArray();
        Assert.Equal(2, boxes.Length);
        Assert.All(boxes, o =>
        {
            Assert.False(o.CanSetBounds);
            Assert.Null(o.Stroke!.EndSection);
        });
        var parsed = RptParser.Parse(new MemoryStream(bytes));
        NativeShapeModel.ApplyForPrint(parsed, bytes);
        Assert.All(parsed.Report!.Sections.SelectMany(s => s.Objects).OfType<BoxObject>(), o => Assert.Null(o.EndSection));
    }

    [Fact]
    public void GroupInsertionRebasesBothWideCoordinatesByTheirOriginalSectionIdentity()
    {
        var original = SetEndpoint(Sample("BasicSyntax.rpt"), 3, 50000, 48000);
        var doc = ReportDocument.Open(original);
        Assert.Equal(3, Box(doc.Layout).Stroke!.EndSection);
        var saved = doc.InsertGroup(new("", "customer.tier", "Ascending"));
        var layout = ReportDocument.Open(saved).Layout;
        var shape = Box(layout);
        Assert.Equal("Report footer", layout.Sections[shape.Stroke!.EndSection!.Value].Name);
        Assert.Equal((5, 48000), (shape.Stroke.EndSection, shape.Stroke.EndBottom));
        Assert.Equal((50000, 48000), (shape.Endpoint!.X, shape.Endpoint.Y));
    }

    [Fact]
    public void AnEmbeddedWideShapeUsesItsOwnSectionsForDesignEditingAndPrint()
    {
        var original = ReplaceContents(ControlTests.Fixture(), "Subdocument 7", _ => StreamBytes(Sample()));
        var doc = ReportDocument.Open(original); var child = Assert.Single(doc.Layout.Subreports);
        var shape = Box(child.Layout);
        Assert.Equal(2, shape.Stroke!.EndSection);
        var changed = doc.SaveDesign(new() { Bounds = { [shape.Id] = shape.Bounds with { Left = 18 } } });
        Assert.Equal(StreamBytes(original), StreamBytes(changed));
        Assert.Equal(StreamBytes(original, "Subdocument 7", "Opaque"), StreamBytes(changed, "Subdocument 7", "Opaque"));
        Assert.Equal(50018, Box(Assert.Single(ReportDocument.Open(changed).Layout.Subreports).Layout).Endpoint!.X);
        var parsed = RptParser.Parse(new MemoryStream(changed));
        NativeShapeModel.ApplyForPrint(parsed, changed);
        var sub = parsed.Report!.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Single().Report!;
        var obj = sub.Sections.SelectMany(s => s.Objects).OfType<BoxObject>().Single();
        Assert.Same(NativeShapeModel.PrintOrder(sub)[2], obj.EndSection);
        Assert.Equal(300, obj.EndBottomTwips);
    }

    private static byte[] DrawingTail(TslvRecord wrapper)
    {
        var drawing = wrapper.ParseChildren()[0];
        return drawing.Data[(8 + drawing.ParseChildren()[0].Data.Length)..];
    }

    private static byte[] SetEndpoint(byte[] source, int section, int x, int y, bool forceWideX = false) =>
        ReplaceContents(source, "", contents =>
        {
            var payload = ContentsCodec.Decode(contents);
            var wrapper = TslvReader.ReadAll(payload).Single(r => r.Tag == 172);
            var drawing = wrapper.ParseChildren()[0];
            int at = 8 + drawing.ParseChildren()[0].Data.Length;
            var body = NativeControlWriter.Frame(169, [..drawing.Data[..at], ..NativeControlWriter.UInt16(section),
                ..NativeShapeGeometry.Coordinate(x, forceWideX), ..NativeShapeGeometry.Coordinate(y), ..drawing.Data[^2..]]);
            var frame = NativeControlWriter.Frame(172, [..body, ..wrapper.Data[(8 + drawing.Data.Length)..]]);
            return ContentsCodec.Encode([..payload[..wrapper.StreamOffset], ..frame, ..payload[(wrapper.StreamOffset + 8 + wrapper.Data.Length)..]], contents);
        });
}
