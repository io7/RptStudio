using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

public sealed class CanvasAuthoringTests
{
    [Fact]
    public void DragUsesThePressPointAndLeavesRoomForTheWholeControl()
    {
        var drag = new CanvasMove(75, 150, 90, 30, 40, 20, false);
        drag.Track(2, 1, 4, 4);
        Assert.False(drag.Started);
        Assert.Equal((75, 150), (drag.Left, drag.Top));
        drag.Track(10, 5, 4, 4);
        Assert.Equal((225, 225), (drag.Left, drag.Top));
        drag.Track(10, 5, 4, 4);
        Assert.Equal((225, 225), (drag.Left, drag.Top));
        drag.Track(500, 500, 4, 4);
        Assert.Equal((510, 270), (drag.Left, drag.Top));
        drag.Track(-500, -500, 4, 4);
        Assert.Equal((0, 0), (drag.Left, drag.Top));
        drag.Track(0, 0, 4, 4);
        Assert.Equal((75, 150), (drag.Left, drag.Top));
    }

    [Fact]
    public void SpanningShapeIgnoresVerticalDragging()
    {
        var drag = new CanvasMove(75, 250, 200, 400, 50, 15, true);
        drag.Track(1, 40, 4, 4);
        Assert.False(drag.Started);
        drag.Track(20, 200, 4, 4);
        Assert.True(drag.Started);
        Assert.Equal((375, 250), (drag.Left, drag.Top));
    }

    [Fact]
    public void MovingAShapeKeepsItsSeparatelyStoredEndpointRepresentable()
    {
        var drag = new CanvasMove(75, 30, 180, 30, 2000, 2000, false, (5, short.MaxValue - 5, short.MaxValue, short.MaxValue));
        drag.Track(-50, 50, 4, 4);
        Assert.Equal((70, 35), (drag.Left, drag.Top));
    }

    [Fact]
    public void WideDrawingCanMoveHorizontallyOnANarrowerPage()
    {
        var drag = new CanvasMove(0, 0, 50000, 300, 700, 25, true, (50000, 300, int.MaxValue, int.MaxValue));
        drag.Track(16, 55, 4, 4);
        Assert.Equal((240, 0), (drag.Left, drag.Top));
        drag.Track(10000, 55, 4, 4);
        Assert.Equal((10499, 0), (drag.Left, drag.Top));
    }

    [Fact]
    public void ArrowKeyNudgesShareDragClampingShiftStepsAndHorizontalOnlyLimits()
    {
        CanvasMove Nudge(int dx, int dy, bool large = false, bool horizontalOnly = false,
            (long X, long Y, int MaxX, int MaxY)? endpoint = null)
        {
            var move = new CanvasMove(75, 150, 90, 30, 40, 20, horizontalOnly, endpoint);
            move.Nudge(dx, dy, large);
            return move;
        }

        Assert.Equal((90, 150), (Nudge(1, 0).Left, Nudge(1, 0).Top));
        Assert.Equal((60, 150), (Nudge(-1, 0).Left, Nudge(-1, 0).Top));
        Assert.Equal((75, 165), (Nudge(0, 1).Left, Nudge(0, 1).Top));
        Assert.Equal((75, 135), (Nudge(0, -1).Left, Nudge(0, -1).Top));
        Assert.Equal((225, 150), (Nudge(1, 0, large: true).Left, Nudge(1, 0, large: true).Top));
        Assert.Equal((75, 270), (Nudge(0, 1, large: true).Left, Nudge(0, 1, large: true).Top));
        Assert.Equal((0, 150), (Nudge(-1, 0, large: true).Left, Nudge(-1, 0, large: true).Top));
        Assert.Equal((75, 0), (Nudge(0, -1, large: true).Left, Nudge(0, -1, large: true).Top));

        // Spanning shape ignores vertical nudges while moving horizontally.
        Assert.Equal((75, 150), (Nudge(0, 1, horizontalOnly: true).Left, Nudge(0, 1, horizontalOnly: true).Top));
        Assert.Equal((75, 150), (Nudge(0, -1, large: true, horizontalOnly: true).Left, Nudge(0, -1, large: true, horizontalOnly: true).Top));
        Assert.Equal((90, 150), (Nudge(1, 0, horizontalOnly: true).Left, Nudge(1, 0, horizontalOnly: true).Top));

        // Endpoint limits clamp arrow moves just like drags.
        var endpoint = (5L, (long)(short.MaxValue - 5), (int)short.MaxValue, (int)short.MaxValue);
        Assert.Equal((70, 150), (Nudge(-1, 0, large: true, endpoint: endpoint).Left, Nudge(-1, 0, large: true, endpoint: endpoint).Top));
        Assert.Equal((75, 155), (Nudge(0, 1, large: true, endpoint: endpoint).Left, Nudge(0, 1, large: true, endpoint: endpoint).Top));
    }

    [Fact]
    public void EndpointClampStaysValidAtTheWideCoordinateLimit()
    {
        var drag = new CanvasMove(75, 30, 180, 30, 2000, 2000, false, (int.MaxValue - 5, 10, int.MaxValue, int.MaxValue));
        drag.Track(50, -50, 4, 4);
        Assert.Equal((80, 20), (drag.Left, drag.Top));
    }

    [Theory]
    [InlineData("Text", 230)]
    [InlineData("Line", 0)]
    [InlineData("Box", 360)]
    public void NewObjectsBelongToTheChosenSectionAndCanBeEditedAgain(string kind, int height)
    {
        byte[] source = ControlTests.Fixture();
        var old = ReportDocument.Open(source);
        int index = old.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var section = old.Layout.Sections[index];
        var bounds = new ObjectBounds(90, section.HeightTwips + 30, 800, height);
        var insert = new NewControl("", index, kind, "New" + kind, bounds, kind == "Text" ? "Blåbær" : null);
        var file = old.InsertControl(insert);
        var report = ReportDocument.Open(file);
        Assert.Equal(file, report.SaveDesign(new()));
        var band = report.Layout.Sections[index];
        Assert.Equal(section.Objects.Count + 1, band.Objects.Count);
        Assert.Equal(bounds.Top + height, band.HeightTwips);
        var added = band.Objects.Single(o => o.Name == insert.Name);
        Assert.Equal((kind, bounds, true), (added.Kind, added.Bounds, added.CanSetBounds));
        var edits = new DesignChanges();
        edits.Bounds[added.Id] = bounds with { Left = 155 };
        if (kind == "Text")
        {
            Assert.Equal("Blåbær", added.Text);
            Assert.Equal("Arial", added.Font!.Family);
            edits.Fonts[added.Id] = added.Font with { Bold = true };
            edits.Labels[added.Id] = "Updated";
        }
        else
        {
            Assert.False(added.VerticalBoundsReadOnly);
            Assert.Equal(1, added.Stroke!.Style);
        }
        var changed = ReportDocument.Open(report.SaveDesign(edits)).Layout.Sections[index].Objects.Single(o => o.Name == insert.Name);
        Assert.Equal(edits.Bounds[added.Id], changed.Bounds);
        if (kind == "Text") { Assert.True(changed.Font!.Bold); Assert.Equal("Updated", changed.Text); }
        Assert.Equal(source, old.SaveDesign(new()));
        Assert.Equal(ReadStream(source, "Subdocument 7", "Contents"), ReadStream(file, "Subdocument 7", "Contents"));
    }

    [Theory]
    [InlineData("Report footer", "Box")]
    [InlineData("Page footer", "Line")]
    public void InsertionUsesPrintOrderForTheEndOfADrawing(string bandName, string kind)
    {
        var document = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt")));
        int index = document.Layout.Sections.ToList().FindIndex(s => s.Name == bandName);
        Assert.NotEqual(index, document.Layout.Sections[index].FileIndex);
        var revised = ReportDocument.Open(document.InsertControl(new("", index, kind, "FooterDrawing", new(100, 50, 600, kind == "Line" ? 0 : 180))));
        var drawing = Assert.Single(revised.Layout.Sections[index].Objects, o => o.Name == "FooterDrawing");
        Assert.Null(drawing.Stroke!.EndSection);
        Assert.False(drawing.VerticalBoundsReadOnly);
        var changes = new DesignChanges { Bounds = { [drawing.Id] = drawing.Bounds with { Top = 90 } } };
        var moved = ReportDocument.Open(revised.SaveDesign(changes)).Layout.Sections[index].Objects.Single(o => o.Name == drawing.Name);
        Assert.Equal(90, moved.Bounds.Top);
    }

    [Fact]
    public void NewDrawingsDeclareTheirShapeInTheBorderRecord()
    {
        foreach (string kind in new[] { "Line", "Box" })
        {
            var records = TslvReader.ReadAll(NativeControlWriter.Write(new("", 0, kind, kind + "1", new(30, 60, 360, kind == "Line" ? 0 : 180))));
            var format = records.Single(r => r.Tag == 237).ParseChildren().Single(r => r.Tag == 236).Data;
            Assert.Equal(kind == "Box" ? 1 : 2, format[25]);
            Assert.Equal(kind == "Box" ? new byte[] { 1, 1, 1, 1 } : new byte[] { 0, 0, 1, 0 }, format[..4]);
        }
    }

    [Fact]
    public void CompactOriginsCanPlaceAndMoveShapesAcrossTheWideEndpointBoundary()
    {
        var report = ReportDocument.Open(ControlTests.Fixture());
        var valid = new NewControl("", 0, "Box", "AtLimit", new(short.MaxValue - 1, 0, 1, 30));
        var revision = ReportDocument.Open(report.InsertControl(valid));
        var box = revision.Layout.Sections[0].Objects.Single(o => o.Name == valid.Name);
        Assert.Equal(valid.Bounds, box.Bounds);
        var pastEnd = box.Bounds with { Left = short.MaxValue };
        var placed = ReportDocument.Open(report.InsertControl(valid with { Bounds = pastEnd }));
        Assert.Equal(32768, placed.Layout.Sections[0].Objects.Single(o => o.Name == valid.Name).Endpoint?.X);
        var moved = ReportDocument.Open(revision.SaveDesign(new() { Bounds = { [box.Id] = pastEnd } }));
        Assert.Equal(32768, moved.Layout.Sections[0].Objects.Single(o => o.Id == box.Id).Endpoint?.X);
        Assert.Throws<ArgumentException>(() => report.InsertControl(valid with { Kind = "Text", Bounds = pastEnd with { Top = 32768 } }));
    }

    [Fact]
    public void ChildInsertionLeavesParentAndOpaqueStreamsUntouched()
    {
        var file = ControlTests.Fixture();
        var doc = ReportDocument.Open(file);
        var child = Assert.Single(doc.Layout.Subreports);
        var inserted = doc.InsertControl(new(child.Id, 0, "Box", "ChildBox", new(5, 10, 200, 170)));
        Assert.Equal(ReadStream(file, "", "Contents"), ReadStream(inserted, "", "Contents"));
        Assert.Equal(ReadStream(file, "Subdocument 7", "Opaque"), ReadStream(inserted, "Subdocument 7", "Opaque"));
        var after = ReportDocument.Open(inserted);
        Assert.Contains(Assert.Single(after.Layout.Subreports).Layout.Sections[0].Objects, o => o.Name == "ChildBox");
        Assert.DoesNotContain(after.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "ChildBox");
    }

    [Fact]
    public void InvalidInsertionsNeverChangeTheSource()
    {
        var source = ControlTests.Fixture();
        var report = ReportDocument.Open(source);
        var valid = new NewControl("", 0, "Text", "NewLabel", new(30, 30, 100, 100));
        foreach (var bad in new[] { valid with { Section = -1 }, valid with { Scope = "/77" }, valid with { Name = "tEXt1" },
            valid with { Kind = "Other" }, valid with { Bounds = new(65500, 0, 600, 240) }, valid with { Text = "two\0lines" } })
            Assert.Throws<ArgumentException>(() => report.InsertControl(bad));
        Assert.Equal(source, report.SaveDesign(new()));
        var legacy = ReportDocument.Open(LegacyArchiveTests.CreateArchive());
        Assert.Throws<ArgumentException>(() => legacy.InsertControl(valid));
    }

    private static byte[] ReadStream(byte[] file, string folder, string name)
    {
        using var root = RootStorage.Open(new MemoryStream(file));
        using var stream = (folder.Length == 0 ? (Storage)root : root.OpenStorage(folder)).OpenStream(name);
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
