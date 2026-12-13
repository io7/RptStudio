using Majorsilence.Crystal.Model;
using RptStudio.Core;
using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

// Align with Object… in the Visual Studio designer uses the same rules as canvas.js alignBounds.
public sealed class CanvasAlignmentTests
{
    private static readonly AlignBox Target = new(300, 40, 1000, 240), Reference = new(1440, 900, 2001, 200);

    private static (AlignBox? Bounds, string? Error) Align(string? edge, AlignBox? reference = null, AlignBox? target = null, int page = 12000) =>
        CanvasAlignment.Align(target ?? Target, reference ?? Reference, edge, page);

    private static AlignBox Left(int left, AlignBox b) => new(left, b.Top, b.Width, b.Height);
    private static AlignBox Width(int width, AlignBox b) => new(b.Left, b.Top, width, b.Height);

    [Fact]
    public void AlignmentCalculatesInTwipsAndChangesOnlyTheLeftEdgeOrTheWidth()
    {
        Assert.Equal(Left(1440, Target), Align("left").Bounds);
        Assert.Equal(Left(2441, Target), Align("right").Bounds);
        // 1940.5 twips rounds up; 1940 stays.
        Assert.Equal(Left(1941, Target), Align("center").Bounds);
        Assert.Equal(1940, Align("center", target: Width(1001, Target)).Bounds?.Left);
        Assert.Equal(Width(2001, Target), Align("width").Bounds);
        foreach (var (edge, _) in CanvasAlignment.Edges)
        {
            var result = Align(edge).Bounds!.Value;
            Assert.Equal((Target.Top, Target.Height), (result.Top, result.Height));
        }
    }

    [Fact]
    public void AlignmentRefusesResultsOffThePageInsteadOfClampingThem()
    {
        // The page edge is allowed; one twip past it, or past the native origin limit, is refused.
        Assert.Equal(11000, Align("left", Left(11000, Reference)).Bounds?.Left);
        Assert.Equal(CanvasAlignment.RightOfPage, Align("left", Left(11001, Reference)).Error);
        Assert.Equal(CanvasAlignment.RightOfPage, Align("width", target: Left(10000, Target)).Error);
        Assert.Equal(CanvasAlignment.RightOfPage, Align("left", new AlignBox(32768, 900, 1, 200), page: 70000).Error);
        Assert.Equal(32767, Align("left", new AlignBox(32767, 900, 1, 200), page: 70000).Bounds?.Left);
        // A negative result is refused, also when it is only half a twip below zero.
        var start = new AlignBox(0, 900, 500, 200);
        Assert.Equal(CanvasAlignment.LeftOfPage, Align("right", start).Error);
        Assert.Equal(CanvasAlignment.LeftOfPage, Align("center", start, Width(501, Target)).Error);
        Assert.Equal(0, Align("center", start, Width(500, Target)).Bounds?.Left);
    }

    [Fact]
    public void AlignmentNeedsRealSizesAnEdgeAndAPageWidth()
    {
        foreach (var bad in new[] { Width(0, Reference), new AlignBox(1440, 900, 2001, 0), Left(-1, Reference), new AlignBox(1440, -1, 2001, 200) })
        {
            var (bounds, error) = Align("left", bad);
            Assert.Null(bounds);
            Assert.Equal(CanvasAlignment.NotSized, error);
        }
        Assert.Equal(CanvasAlignment.NotSized, Align("left", target: Width(0, Target)).Error);
        Assert.Equal(CanvasAlignment.NoEdge, Align("top").Error);
        Assert.Equal(CanvasAlignment.NoEdge, Align(null).Error);
        Assert.Equal(CanvasAlignment.UnknownPage, Align("left", page: 0).Error);
        Assert.Equal(CanvasAlignment.UnknownPage, Align("left", page: -1).Error);
    }

    [Fact]
    public void AnAlignedObjectIsANoOpAndTheEdgesKeepTheirOrder()
    {
        var aligned = Align("center").Bounds!.Value;
        Assert.True(Align("center", target: aligned).Bounds!.Value.SameAs(aligned));
        Assert.Equal(new[] { "left", "right", "center", "width" }, CanvasAlignment.Edges.Select(e => e.Value));
        Assert.Equal(new[] { "Left edges", "Right edges", "Horizontal centers", "Same width" }, CanvasAlignment.Edges.Select(e => e.Text));
    }

    [Theory]
    [InlineData("Text", "Text1", "Customer", "Customer (Text1)")]
    [InlineData("Field heading", "Heading", "Heading", "Heading")]
    [InlineData("Field", "TotalDueAmt", "{statement.total_due}", "TotalDueAmt")]
    [InlineData("Text", "", "  Total  ", "Total")]
    [InlineData("Text", "Text2", " ", "Text2")]
    [InlineData("Field", "", "{x}", "{x}")]
    [InlineData("Text", "", "", "Text")]
    [InlineData("Text", "Text3", "First line\r\nSecond line", "First line Second line (Text3)")]
    public void ReferencesAreNamedLikeTheVSCodeOutline(string kind, string name, string text, string expected) =>
        Assert.Equal(expected, CanvasAlignment.ObjectLabel(kind, name, text));

    [Fact]
    public void ReferencesThatReadAlikeGetTheirNameThenANumber()
    {
        var labels = CanvasAlignment.ChoiceLabels(new[]
        {
            ("Details · Amount", "Field1"), ("Details · Amount", "Field2"),
            ("Page header · Amount (Text1)", "Text1"), ("Page header · Amount (Text1)", "Text1"),
            ("Details · Box", ""), ("Report footer · Total", "Total"), ("Details · Box", ""),
        });
        Assert.Equal(new[]
        {
            "Details · Amount (Field1)", "Details · Amount (Field2)",
            "Page header · Amount (Text1) #1", "Page header · Amount (Text1) #2",
            "Details · Box #1", "Report footer · Total", "Details · Box #2",
        }, labels);
        Assert.Empty(CanvasAlignment.ChoiceLabels(Array.Empty<(string, string)>()));
    }

    [Fact]
    public void TheDefaultReferenceIsTheMostOverlappingObjectInAnotherSection()
    {
        var target = new AlignBox(1000, 0, 800, 200);
        var choices = new List<(int, AlignBox)>
        {
            (1, new AlignBox(1000, 0, 800, 200)),
            (2, new AlignBox(5000, 0, 500, 200)),
            (3, new AlignBox(1200, 0, 300, 200)),
            (4, new AlignBox(900, 0, 400, 200)),
        };
        // Overlap 300 twice: the first in canvas order wins. Another section beats a full overlap at home.
        Assert.Equal(2, CanvasAlignment.DefaultReference(target, 1, choices));
        Assert.Equal(1, CanvasAlignment.DefaultReference(target, 1, choices.Take(2).ToList()));
        // With only the home section, the nearest object is the most overlapping one.
        Assert.Equal(1, CanvasAlignment.DefaultReference(target, 1, new List<(int, AlignBox)>
            { (1, new AlignBox(5000, 0, 10, 200)), (1, new AlignBox(1900, 0, 10, 200)) }));
    }

    // The designer aligns with the pending bounds of the reference and records one bounds edit
    // beside the other pending edits. The native save then writes all of them.
    [Fact]
    public void AnAlignmentToAPendingReferenceSavesWithTheOtherPendingEdits()
    {
        var report = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt")));
        static AlignBox Box(ObjectBounds b) => new(b.Left, b.Top, b.Width, b.Height);
        static bool Movable(LayoutObject o) =>
            o.Kind is "Text" or "Field heading" or "Field" && o.CanSetBounds && o.Endpoint == null && CanvasAlignment.Sized(Box(o.Bounds));
        var sections = report.Layout.Sections;
        var home = sections.First(s => s.Objects.Any(o => Movable(o) && o.Kind != "Field" && o.Editable));
        var target = home.Objects.First(o => Movable(o) && o.Kind != "Field" && o.Editable);
        var reference = sections.Where(s => !ReferenceEquals(s, home)).SelectMany(s => s.Objects).First(o => Movable(o) && o.Kind == "Field");
        var dragged = reference.Bounds with { Left = reference.Bounds.Left + (reference.Bounds.Left >= 15 ? -15 : 15) };
        var (aligned, error) = CanvasAlignment.Align(Box(target.Bounds), Box(dragged), "left", report.Layout.WidthTwips);
        Assert.Null(error);
        var box = aligned!.Value;
        var bounds = new ObjectBounds(box.Left, box.Top, box.Width, box.Height);
        Assert.Equal(target.Bounds with { Left = dragged.Left }, bounds);
        var edits = new DesignChanges
        {
            Labels = { [target.Id] = "Aligned heading" },
            Bounds = { [reference.Id] = dragged, [target.Id] = bounds },
        };
        var saved = ReportDocument.Open(report.SaveDesign(edits)).Layout.Sections.SelectMany(s => s.Objects).ToList();
        var savedTarget = saved.Single(o => o.Name == target.Name);
        Assert.Equal(bounds, savedTarget.Bounds);
        Assert.Equal("Aligned heading", savedTarget.Text);
        Assert.Equal(dragged, saved.Single(o => o.Name == reference.Name).Bounds);
    }
}
