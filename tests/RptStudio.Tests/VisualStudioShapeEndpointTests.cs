using Majorsilence.Crystal.Model;
using RptStudio.Core;
using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

public sealed class VisualStudioShapeEndpointTests
{
    private static LayoutObject Named(ReportDocument doc, string name) =>
        doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);

    private static string? Validate(LayoutObject obj, ObjectBounds bounds) =>
        ShapeEndpointRules.Validate(EndpointAt(obj, bounds));

    private static (long X, long Y, int MaxX, int MaxY) EndpointAt(LayoutObject obj, ObjectBounds bounds)
    {
        var end = obj.Endpoint!;
        return ShapeEndpointRules.At(
            obj.Kind, obj.VerticalBoundsReadOnly,
            (obj.Bounds.Left, obj.Bounds.Top, obj.Bounds.Width, obj.Bounds.Height),
            (bounds.Left, bounds.Top, bounds.Width, bounds.Height),
            end.X, end.Y, end.ReversedWidth, end.MaxX, end.MaxY);
    }

    [Fact]
    public void VerticalAndWord0LinesWithRightEqualToLeftPassHostPrecheckAndSave()
    {
        // Fictional vertical line drawn upward in section 0 with right == left and negative stored height.
        var inserted = ReportDocument.Open(ReportDocument.CreateBlank())
            .InsertControl(new("", 0, "Line", "GuideRule", new(120, 400, 0, 200)));
        var upward = SpanningDrawingRecordTests.SetTail(inserted, "GuideRule", 0, right: 120, bottom: 100, height: -300, width: 0, word: 0);
        var doc = ReportDocument.Open(upward);
        var line = Named(doc, "GuideRule");
        Assert.True(line.CanSetBounds);
        Assert.False(line.VerticalBoundsReadOnly);
        Assert.Equal(new ObjectBounds(120, 100, 0, 300), line.Bounds);
        Assert.Equal(new ShapeEndpoint(120, 100, false, true), line.Endpoint);

        var taller = line.Bounds with { Height = 500 };
        Assert.Null(Validate(line, taller));
        Assert.Equal((120L, 600L, int.MaxValue, int.MaxValue), EndpointAt(line, taller));
        var savedTaller = Named(ReportDocument.Open(doc.SaveDesign(new() { Bounds = { [line.Id] = taller } })), "GuideRule");
        Assert.Equal(taller, savedTaller.Bounds);
        Assert.Equal(new ShapeEndpoint(120, 600, false, false), savedTaller.Endpoint);

        var horizontal = line.Bounds with { Width = 600, Height = 0 };
        Assert.Null(Validate(line, horizontal));
        var savedHorizontal = Named(ReportDocument.Open(doc.SaveDesign(new() { Bounds = { [line.Id] = horizontal } })), "GuideRule");
        Assert.Equal(horizontal, savedHorizontal.Bounds);
        Assert.Equal(new ShapeEndpoint(720, 100, false, false), savedHorizontal.Endpoint);

        // Fictional word-0 line storing right == left with a nonzero width; straightening to vertical or narrowing must pass.
        var slantBytes = ReportDocument.Open(ReportDocument.CreateBlank())
            .InsertControl(new("", 0, "Line", "SlantRule", new(100, 40, 800, 200)) { AllowDiagonalLines = true });
        var slantDoc = ReportDocument.Open(slantBytes);
        var slant = Named(slantDoc, "SlantRule");
        Assert.Equal(new ObjectBounds(100, 40, 800, 200), slant.Bounds);
        Assert.Equal(new ShapeEndpoint(100, 240, false, false), slant.Endpoint);

        var straightened = slant.Bounds with { Width = 0 };
        Assert.Null(Validate(slant, straightened));
        var savedStraight = Named(ReportDocument.Open(slantDoc.SaveDesign(new() { Bounds = { [slant.Id] = straightened } })), "SlantRule");
        Assert.Equal(straightened, savedStraight.Bounds);
        Assert.Equal(new ShapeEndpoint(100, 240, false, false), savedStraight.Endpoint);

        var narrowed = slant.Bounds with { Width = 300 };
        Assert.Null(Validate(slant, narrowed));
        Assert.Equal((100L, 240L, int.MaxValue, int.MaxValue), EndpointAt(slant, narrowed));
        var savedNarrowed = Named(ReportDocument.Open(slantDoc.SaveDesign(new() { AllowDiagonalLines = true, Bounds = { [slant.Id] = narrowed } })), "SlantRule");
        Assert.Equal(narrowed, savedNarrowed.Bounds);
        Assert.Equal(new ShapeEndpoint(100, 240, false, false), savedNarrowed.Endpoint);
    }

    [Fact]
    public void SpanningVerticalLinePassesHostPrecheckAndDragClamp()
    {
        var created = ReportDocument.Open(ReportDocument.CreateBlank())
            .InsertControl(new("", 0, "Line", "SpanGuide", new(720, 40, 0, 120)));
        var doc = ReportDocument.Open(created);
        var spanning = doc.SetDrawingDestination(new(Named(doc, "SpanGuide").Id, 2, 160));
        var staleRight = SpanningDrawingRecordTests.SetTail(spanning, "SpanGuide", 2, right: 500, bottom: 160, height: 120, width: 0, word: 0);
        var spanDoc = ReportDocument.Open(staleRight);
        var guide = Named(spanDoc, "SpanGuide");
        Assert.True(guide.VerticalBoundsReadOnly);
        Assert.Equal(new ShapeEndpoint(500, 160, false, false), guide.Endpoint);

        var moved = guide.Bounds with { Left = 100 };
        Assert.Null(Validate(guide, moved));
        Assert.Equal((100L, 160L, int.MaxValue, int.MaxValue), EndpointAt(guide, moved));
        var saved = Named(ReportDocument.Open(spanDoc.SaveDesign(new() { Bounds = { [guide.Id] = moved } })), "SpanGuide");
        Assert.Equal(moved, saved.Bounds);
        Assert.Equal(new ShapeEndpoint(100, 160, false, false), saved.Endpoint);

        var drag = new CanvasMove(guide.Bounds.Left, guide.Bounds.Top, guide.Bounds.Width, guide.Bounds.Height,
            600, 200, guide.VerticalBoundsReadOnly, EndpointAt(guide, guide.Bounds));
        drag.Track(-60, 0, 4, 4);
        Assert.Equal((0, 40), (drag.Left, drag.Top));

        // Fictional spanning wide line storing right == left straightened to vertical.
        var wideCreated = ReportDocument.Open(ReportDocument.CreateBlank())
            .InsertControl(new("", 0, "Line", "WideSpanLine", new(100, 40, 0, 120)));
        var wideSpan = SpanningDrawingRecordTests.SetTail(wideCreated, "WideSpanLine", 2, right: 100, bottom: 160, height: 120, width: 800, word: 0);
        var wideDoc = ReportDocument.Open(wideSpan);
        var wideLine = Named(wideDoc, "WideSpanLine");
        Assert.True(wideLine.VerticalBoundsReadOnly);
        Assert.Equal(new ObjectBounds(100, 40, 800, 120), wideLine.Bounds);
        Assert.Equal(new ShapeEndpoint(100, 160, false, false), wideLine.Endpoint);

        var vertical = wideLine.Bounds with { Width = 0 };
        Assert.Null(Validate(wideLine, vertical));
        var savedVertical = Named(ReportDocument.Open(wideDoc.SaveDesign(new() { Bounds = { [wideLine.Id] = vertical } })), "WideSpanLine");
        Assert.Equal(vertical, savedVertical.Bounds);
        Assert.Equal(new ShapeEndpoint(100, 160, false, false), savedVertical.Endpoint);
    }

    [Fact]
    public void BoxWithNegativeStoredHeightPassesHostPrecheckDragClampAndSave()
    {
        var created = ReportDocument.Open(ReportDocument.CreateBlank())
            .InsertControl(new("", 0, "Box", "FrameBox", new(100, 400, 480, 300)));
        var negativeHeight = SpanningDrawingRecordTests.SetTail(created, "FrameBox", 0, right: 580, bottom: 100, height: -300, width: 480, word: 0xFFFF);
        var doc = ReportDocument.Open(negativeHeight);
        var box = Named(doc, "FrameBox");
        Assert.True(box.CanSetBounds);
        Assert.False(box.VerticalBoundsReadOnly);
        Assert.Equal(new ObjectBounds(100, 100, 480, 300), box.Bounds);
        Assert.Equal(new ShapeEndpoint(580, 100, false, true), box.Endpoint);

        var taller = box.Bounds with { Height = 500 };
        Assert.Null(Validate(box, taller));
        Assert.Equal((580L, 600L, int.MaxValue, int.MaxValue), EndpointAt(box, taller));
        var savedTaller = Named(ReportDocument.Open(doc.SaveDesign(new() { Bounds = { [box.Id] = taller } })), "FrameBox");
        Assert.Equal(taller, savedTaller.Bounds);
        Assert.Equal(new ShapeEndpoint(580, 600, false, false), savedTaller.Endpoint);

        var movedAndGrown = box.Bounds with { Top = 50, Height = 450 };
        Assert.Null(Validate(box, movedAndGrown));
        var savedMoved = Named(ReportDocument.Open(doc.SaveDesign(new() { Bounds = { [box.Id] = movedAndGrown } })), "FrameBox");
        Assert.Equal(movedAndGrown, savedMoved.Bounds);
        Assert.Equal(new ShapeEndpoint(580, 500, false, false), savedMoved.Endpoint);

        // Dragging after a pending resize uses the normalized own-section endpoint, not a negative reversed delta.
        var drag = new CanvasMove(taller.Left, taller.Top, taller.Width, taller.Height,
            600, 600, box.VerticalBoundsReadOnly, EndpointAt(box, taller));
        drag.Track(0, -20, 4, 4);
        Assert.Equal((100, 0), (drag.Left, drag.Top));

        // Fictional spanning box with negative stored height keeps its stored bottom when moved horizontally.
        var spanBytes = SpanningDrawingRecordTests.SetTail(created, "FrameBox", 2, right: 580, bottom: 20, height: -20, width: 480, word: 0xFFFF);
        var spanDoc = ReportDocument.Open(spanBytes);
        var spanBox = Named(spanDoc, "FrameBox");
        Assert.True(spanBox.VerticalBoundsReadOnly);
        Assert.Equal(new ShapeEndpoint(580, 20, false, true), spanBox.Endpoint);

        var shifted = spanBox.Bounds with { Left = 200 };
        Assert.Null(Validate(spanBox, shifted));
        var savedSpan = Named(ReportDocument.Open(spanDoc.SaveDesign(new() { Bounds = { [spanBox.Id] = shifted } })), "FrameBox");
        Assert.Equal(shifted, savedSpan.Bounds);
        Assert.Equal(new ShapeEndpoint(680, 20, false, false), savedSpan.Endpoint);
    }

    [Fact]
    public void GenuinelyInvalidShapeEndpointsRemainRefusedAndNonShapesStayUnchanged()
    {
        var boxBase = ReportDocument.Open(ReportDocument.CreateBlank())
            .InsertControl(new("", 0, "Box", "SpanBox", new(500, 40, 400, 120)));

        // Spanning box moved so stored right would become negative.
        var underflowDoc = ReportDocument.Open(SpanningDrawingRecordTests.SetTail(boxBase, "SpanBox", 2, right: 200, bottom: 160, height: 120, width: 400, word: 0xFFFF));
        var underflowBox = Named(underflowDoc, "SpanBox");
        var tooFarLeft = underflowBox.Bounds with { Left = 100 };
        Assert.Contains("The shape endpoint must stay between 0 and", Validate(underflowBox, tooFarLeft));
        Assert.Throws<ArgumentException>(() => underflowDoc.SaveDesign(new() { Bounds = { [underflowBox.Id] = tooFarLeft } }));
        var bounds = underflowBox.Bounds;
        var drag = new CanvasMove(bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            600, 200, underflowBox.VerticalBoundsReadOnly, EndpointAt(underflowBox, bounds));
        drag.Track(-60, 0, 4, 4);
        Assert.Equal((300, 40), (drag.Left, drag.Top));
        Assert.Equal(0L, EndpointAt(underflowBox, bounds with { Left = drag.Left }).X);

        // Spanning box with reversed width grown so stored right would become negative.
        var reversedDoc = ReportDocument.Open(SpanningDrawingRecordTests.SetTail(boxBase, "SpanBox", 2, right: 200, bottom: 160, height: 120, width: -400, word: 0xFFFF));
        var reversedBox = Named(reversedDoc, "SpanBox");
        var tooWide = reversedBox.Bounds with { Width = 700 };
        Assert.Contains("The shape endpoint must stay between 0 and", Validate(reversedBox, tooWide));
        Assert.Throws<ArgumentException>(() => reversedDoc.SaveDesign(new() { Bounds = { [reversedBox.Id] = tooWide } }));

        // Spanning box moved past int.MaxValue.
        var maxDoc = ReportDocument.Open(SpanningDrawingRecordTests.SetTail(boxBase, "SpanBox", 2, right: int.MaxValue, bottom: 160, height: 120, width: 400, word: 0xFFFF));
        var maxBox = Named(maxDoc, "SpanBox");
        var pastMax = maxBox.Bounds with { Left = 501 };
        Assert.Contains("The shape endpoint must stay between 0 and", Validate(maxBox, pastMax));
        Assert.Throws<ArgumentException>(() => maxDoc.SaveDesign(new() { Bounds = { [maxBox.Id] = pastMax } }));

        // Preserved move of an own-section diagonal line whose stored right would become negative.
        var diagBase = ReportDocument.Open(ReportDocument.CreateBlank())
            .InsertControl(new("", 0, "Line", "DiagRule", new(500, 40, 800, 200)) { AllowDiagonalLines = true });
        var diagDoc = ReportDocument.Open(SpanningDrawingRecordTests.SetTail(diagBase, "DiagRule", 0, right: 100, bottom: 240, height: 200, width: 800, word: 0));
        var diag = Named(diagDoc, "DiagRule");
        var movedDiag = diag.Bounds with { Left = 200 };
        Assert.Contains("The shape endpoint must stay between 0 and", Validate(diag, movedDiag));
        Assert.Throws<ArgumentException>(() => diagDoc.SaveDesign(new() { Bounds = { [diag.Id] = movedDiag } }));

        // Preserved move of a spanning wide line whose stored right would become negative.
        var spanWideDoc = ReportDocument.Open(SpanningDrawingRecordTests.SetTail(diagBase, "DiagRule", 2, right: 100, bottom: 160, height: 200, width: 800, word: 0));
        var spanWide = Named(spanWideDoc, "DiagRule");
        var movedWide = spanWide.Bounds with { Left = 200 };
        Assert.Contains("The shape endpoint must stay between 0 and", Validate(spanWide, movedWide));
        Assert.Throws<ArgumentException>(() => spanWideDoc.SaveDesign(new() { Bounds = { [spanWide.Id] = movedWide } }));

        // Legacy 15-bit endpoint limit (null MaxX/MaxY) remains enforced when present.
        Assert.Contains("The shape endpoint must stay between 0 and",
            ShapeEndpointRules.Validate(ShapeEndpointRules.At("Box", false, (100, 40, 400, 200), (32500, 40, 400, 200),
                500, 240, false, null, null)));

        // Non-shape controls keep Endpoint == null and edit normally.
        var textDoc = ReportDocument.Open(ReportDocument.Open(ReportDocument.CreateBlank())
            .InsertControl(new("", 0, "Text", "TitleLabel", new(120, 40, 1200, 240), "Example heading")));
        var label = Named(textDoc, "TitleLabel");
        Assert.Null(label.Endpoint);
        var movedLabel = label.Bounds with { Left = 240 };
        Assert.Equal(movedLabel, Named(ReportDocument.Open(textDoc.SaveDesign(new() { Bounds = { [label.Id] = movedLabel } })), "TitleLabel").Bounds);
    }
}
