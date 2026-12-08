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
        var original = source.InsertControl(new("", 0, kind, "Drawing", new(30, 30, 100, kind == "Line" ? 0 : 100)));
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
        // The box ends in its own section, so its bounds come from the stored right and bottom. Restoring
        // them restores those coordinates and stores matching sizes, as SP40 stores such a drawing.
        var restored = TslvReader.ReadAll(Payload(ReportDocument.Open(saved).SaveDesign(new() { Bounds = { [box.Id] = box.Bounds } })));
        var first = TslvReader.ReadAll(Payload(original));
        Assert.Equal(DrawingTail(first.Single(r => r.Tag == 172)), DrawingTail(restored.Single(r => r.Tag == 172)));
        Assert.Equal(others.Select(r => (r.Tag, Convert.ToHexString(r.Data))),
            restored.Where(r => r.Tag != 172).Select(r => (r.Tag, Convert.ToHexString(r.Data))));
        var header = restored.Single(r => r.Tag == 172).ParseChildren()[0].ParseChildren()[0];
        Assert.Equal((box.Bounds.Width, box.Bounds.Height), (header.ReadInt32BE(0), header.ReadInt32BE(4)));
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
    public void CoincidentWideAndCompactBoxesKeepTheirOwnSectionDestinations()
    {
        // A fixed-tail decoder would mistake the compact right edge (3) for the section index.
        var doc = ReportDocument.Open(SetEndpoint(Sample(), 2, 3, 50000));
        var bytes = doc.InsertControl(new("", 1, "Box", "SecondBox", Box(doc.Layout).Bounds));
        var reopened = ReportDocument.Open(bytes);
        var first = Box(reopened.Layout);
        var second = reopened.Layout.Sections[1].Objects.Single(o => o.Name == "SecondBox");
        Assert.True(first.CanSetBounds && second.CanSetBounds);
        Assert.Equal((2, 50000), (first.Stroke!.EndSection, first.Stroke.EndBottom));
        Assert.Null(second.Stroke!.EndSection);
        var parsed = RptParser.Parse(new MemoryStream(bytes));
        NativeShapeModel.ApplyForPrint(parsed, bytes);
        var model = parsed.Report!;
        var owner = NativeShapeModel.PrintOrder(model)[1];
        var shapes = owner.Objects.OfType<BoxObject>().ToArray();
        Assert.Equal(2, shapes.Length);
        Assert.Same(NativeShapeModel.PrintOrder(model)[2], shapes[0].EndSection);
        Assert.Equal(50000, shapes[0].EndBottomTwips);
        Assert.Null(shapes[1].EndSection);

        // A partial parse no longer proves which of the two native wrappers owns the model shape.
        owner.Objects.Remove(shapes[1]);
        var partial = NativeShapeModel.Apply(model, NativeShapeModel.PrintOrder(model), parsed.RawChunks);
        Assert.False(partial.ContainsKey(shapes[0]));
        Assert.Null(shapes[0].EndSection);
    }

    [Theory]
    [InlineData("Box", 360)]
    [InlineData("Line", 0)]
    public void CoincidentDrawingsRetainSeparateNamesFormattingAndEditableBounds(string kind, int height)
    {
        var bytes = Sample("BasicSyntax.rpt");
        foreach (var name in new[] { "Under", "Over" })
            bytes = ReportDocument.Open(bytes).InsertControl(new("", 0, kind, name, new(0, 0, 720, height)));
        var doc = ReportDocument.Open(bytes);
        LayoutObject Drawing(ReportDocument report, string name) => report.Layout.Sections[0].Objects.Single(o => o.Name == name);
        var under = Drawing(doc, "Under");
        var over = Drawing(doc, "Over");
        Assert.NotEqual(under.Id, over.Id);
        Assert.NotEqual(under.FormatIndex, over.FormatIndex);
        Assert.True(under.CanSetBounds && over.CanSetBounds);
        var style = over.DrawingStyle! with { WidthTwips = 40, Color = "#123456" };
        doc = ReportDocument.Open(doc.SaveDesign(new() { DrawingStyles = { [over.Id] = style } }));
        Assert.Equal(under.DrawingStyle, Drawing(doc, "Under").DrawingStyle);
        Assert.Equal(style, Drawing(doc, "Over").DrawingStyle);
        var moved = over.Bounds with { Left = 90 };
        doc = ReportDocument.Open(doc.SaveDesign(new() { Bounds = { [Drawing(doc, "Over").Id] = moved } }));
        Assert.Equal(under.Bounds, Drawing(doc, "Under").Bounds);
        Assert.Equal(moved, Drawing(doc, "Over").Bounds);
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

    [Theory]
    [InlineData(3, 50000)]
    [InlineData(3, 300)]
    [InlineData(2, 32768)]
    public void RetargetingTheWideFramePreservesItsOtherNativeFields(int section, int bottom)
    {
        var original = Sample();
        var doc = ReportDocument.Open(original);
        var box = Box(doc.Layout);
        Assert.True(box.CanSetDestination);
        Assert.Equal(original, doc.SetDrawingDestination(new(box.Id, 2, 300)));
        var saved = doc.SetDrawingDestination(new(box.Id, section, bottom));
        var reopened = Box(ReportDocument.Open(saved).Layout);
        // SP40 stores the distance from the top to the end bottom as the height of a drawing that ends in a later section.
        Assert.Equal(box.Bounds with { Height = Math.Abs(bottom - box.Bounds.Top) }, reopened.Bounds);
        Assert.Equal((section, bottom, box.Endpoint!.X), (reopened.Stroke!.EndSection, reopened.Endpoint!.Y, reopened.Endpoint.X));
        var before = TslvReader.ReadAll(Payload(original));
        var after = TslvReader.ReadAll(Payload(saved));
        var changed = Assert.Single(before.Zip(after), pair => !pair.First.Data.SequenceEqual(pair.Second.Data));
        Assert.Equal(172, changed.First.Tag);
        var oldTail = DrawingTail(changed.First);
        var newTail = DrawingTail(changed.Second);
        Assert.Equal(oldTail[2..6], newTail[2..6]); // Preserve the four-byte horizontal endpoint.
        Assert.Equal(oldTail[^2..], newTail[^2..]); // Preserve native drawing flags.
        Assert.Equal(before.Select(r => r.Tag), after.Select(r => r.Tag));
        Assert.Equal(Payload(original), Payload(ReportDocument.Open(saved).SetDrawingDestination(new(box.Id, 2, 300))));
    }

    [Fact]
    public void BringingAGroupFrameBackToItsOwnSectionSetsItsNativeHeight()
    {
        var doc = ReportDocument.Open(Sample("GroupDrawings.rpt"));
        var frame = doc.Layout.Sections[2].Objects.Single(o => o.Name == "GroupFrame");
        var pending = new DesignChanges { Bounds = { [frame.Id] = frame.Bounds with { Left = 1120 } } };
        var bytes = new NativeEdit(doc.Layout.Revision!, pending, SetDrawingDestination:new(frame.Id, 2, 160)).Apply(doc);
        var reopened = ReportDocument.Open(bytes);
        var local = reopened.Layout.Sections[2].Objects.Single(o => o.Id == frame.Id);
        Assert.False(local.VerticalBoundsReadOnly);
        Assert.Null(local.Stroke!.EndSection);
        Assert.Equal((1120, 40, 480, 120), (local.Bounds.Left, local.Bounds.Top, local.Bounds.Width, local.Bounds.Height));
        Assert.Equal((1600, 160), (local.Endpoint!.X, local.Endpoint.Y));
        var cross = ReportDocument.Open(reopened.SetDrawingDestination(new(local.Id, 4, 200)));
        var moved = cross.Layout.Sections[2].Objects.Single(o => o.Id == local.Id);
        Assert.True(moved.VerticalBoundsReadOnly);
        Assert.Equal("Group footer 0", cross.Layout.Sections[moved.Stroke!.EndSection!.Value].Name);
        Assert.Equal(200, moved.Stroke.EndBottom);
        // The stored height is the distance from the top to the end bottom, as SP40 stores it.
        Assert.Equal(local.Bounds with { Height = 160 }, moved.Bounds);
    }

    [Fact]
    public void EmbeddedDestinationsStayInTheChildAndInvalidTargetsDoNotProduceAReport()
    {
        var original = Sample("EmbeddedGroupDrawings.rpt");
        var doc = ReportDocument.Open(original);
        var sub = Assert.Single(doc.Layout.Subreports).Layout;
        var frame = sub.Sections[2].Objects.Single(o => o.Name == "GroupFrame");
        var saved = doc.SetDrawingDestination(new(frame.Id, 4, 220));
        Assert.Equal(StreamBytes(original), StreamBytes(saved));
        Assert.Equal(220, Assert.Single(ReportDocument.Open(saved).Layout.Subreports).Layout.Sections[2]
            .Objects.Single(o => o.Id == frame.Id).Endpoint!.Y);
        foreach (var (target, offset) in new[] { (1, 300), (sub.Sections.Count, 20), (4, -1), (2, 39), (2, 70000) })
            Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(frame.Id, target, offset)));
        var bad = ReportDocument.Open(SetEndpoint(Sample(), 91, 50000, 50));
        Assert.False(Box(bad.Layout).CanSetDestination);
        Assert.Throws<ArgumentException>(() => bad.SetDrawingDestination(new(Box(bad.Layout).Id, 1, 70)));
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
