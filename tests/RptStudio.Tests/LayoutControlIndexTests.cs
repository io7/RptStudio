using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class LayoutControlIndexTests
{
    private static readonly ObjectBounds Bounds = new(60, 90, 1200, 240);

    private static ControlRecord Record(int start, string name, string kind = "Text", int section = 2,
        string? grid = null, ObjectBounds? bounds = null) => new()
    {
        Start = start, End = start + 2, Kind = kind, Section = section, GridId = grid,
        Name = name, Id = $"o:{start}", Bounds = bounds ?? Bounds,
        ObjectName = name.Length == 0 ? null : new(name, 0, 0)
    };

    private static LayoutControlIndex Index(params ControlRecord[] records) =>
        new(records, new Dictionary<ShapeObject, (int, bool, bool)>());

    [Fact]
    public void HeadingCanSupplyTextOnceButAnotherSectionOrGridCannot()
    {
        var heading = Record(5, "Heading", "Field heading");
        var text = new TextObject { Name = "Heading", Bounds = Bounds };
        var index = Index(Record(1, "Heading", section: 1), heading, Record(8, "Heading", grid: "g"),
            Record(12, "Heading", bounds: Bounds with { Left = 61 }), Record(16, "Heading", "Field"));

        Assert.Same(heading, index.Match(text, 2, "Text").Control);
        Assert.Null(index.Match(text, 2, "Text").Control);
        Assert.Same(heading, Index(heading).Match(text, 2, "Text").Control);
    }

    [Fact]
    public void NameWinsBeforeAnonymousFallback()
    {
        var explicitName = Record(4, "Price");
        var anonymous = Record(1, "");
        var index = Index(anonymous, explicitName);
        var text = new TextObject { Name = "Price", Bounds = Bounds };
        Assert.Same(explicitName, index.Match(text, 2, "Text").Control);
        Assert.Same(anonymous, index.Match(text, 2, "Text").Control);
        Assert.Null(index.Match(text, 2, "Text").Control);
    }

    [Fact]
    public void ASharedDisplayNameIsNotAnEditTarget()
    {
        var index = Index(Record(1, "Heading"), Record(4, "Heading"));
        var text = new TextObject { Bounds = Bounds };
        var result = index.Match(text, 2, "Text");
        Assert.Null(result.Control);
        Assert.Equal("Heading", result.DisplayName);
        Assert.Null(index.Match(new TextObject { Name = "Heading", Bounds = Bounds }, 2, "Text").Control);

        var left = Record(1, "Left");
        var different = Index(left, Record(4, "Right"));
        Assert.Equal((null, ""), different.Match(text, 2, "Text"));
        Assert.Same(left, different.Match(new TextObject { Name = "Left", Bounds = Bounds }, 2, "Text").Control);
    }

    [Theory]
    [InlineData("Divider", true)]
    [InlineData("rule", false)]
    public void DrawingIdentityRequiresAnUnambiguousNativeName(string secondName, bool unique)
    {
        var line = new LineObject { Bounds = Bounds };
        var original = Record(1, "Rule", "Line");
        var shapes = new Dictionary<ShapeObject, (int, bool, bool)> { [line] = (1, true, true) };
        var index = new LayoutControlIndex([original, Record(4, secondName, "Line")], shapes);
        Assert.True(original.EndsInOwnSection);
        Assert.Same(unique ? original : null, index.Match(line, 2, "Line").Control);
    }

    [Fact]
    public void SparsePicturesKeepNativeDrawingOrderAndMatchOnlyByUniqueSource()
    {
        var logo = Record(1, "Logo", "BLOB field");
        var photo = Record(4, "Photo", "BLOB field");
        var index = Index(logo, photo);
        var empty = Bounds with { Width = 0, Height = 0 };
        var sparse = new ImageObject { Bounds = empty };
        Assert.False(index.DeferGraphic(sparse, 3, "BLOB field"));
        Assert.True(index.DeferGraphic(sparse, 2, "BLOB field"));
        Assert.Null(index.GraphicSource(logo));
        Assert.Null(index.GraphicSource(photo));
        var named = new ImageObject { Name = "Photo", Bounds = empty };
        Assert.True(index.DeferGraphic(named, 2, "BLOB field"));
        Assert.Same(named, index.GraphicSource(photo));
        Assert.Equal([logo, photo], index.RemainingGraphics(2));

        var single = Index(logo);
        Assert.True(single.DeferGraphic(sparse, 2, "BLOB field"));
        Assert.Same(sparse, single.GraphicSource(logo));
    }
}
