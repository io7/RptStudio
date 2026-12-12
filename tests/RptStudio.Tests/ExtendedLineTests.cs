using System.Buffers.Binary;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class ExtendedLineTests
{
    private static ReportDocument Open() =>
        ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt")));

    private static LayoutObject Line(ReportDocument doc) => doc.Layout.Sections[2].Objects.Single(o => o.Name == "Slope");

    // Exercise both editors' wire contract against the strict edit reader. No opt-in lives in the report.
    private static byte[] Edit(ReportDocument doc, object operation)
    {
        var json = JsonSerializer.Serialize(operation);
        return JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(true))!.Apply(doc);
    }

    [Theory]
    [InlineData(800, 200, 200)]
    [InlineData(800, 0, 200)]
    [InlineData(0, 200, 200)]
    [InlineData(0, 200, 40000)]
    public void PlaceOrResizeInExtendedMode(int width, int height, int finalHeight)
    {
        var doc = Open();
        byte[] bytes = Edit(doc, new
        {
            revision = doc.Layout.Revision,
            insert = new { scope = "", section = 2, kind = "Line", name = "Slope",
                bounds = new { left = 1500, top = 40, width, height }, allowDiagonalLines = true }
        });
        if (width != 800 || height != finalHeight)
        {
            doc = ReportDocument.Open(bytes);
            bytes = Edit(doc, new
            {
                doc.Layout.Revision,
                Changes = new { AllowDiagonalLines = true,
                    Bounds = new Dictionary<string, object> { [Line(doc).Id] = new { Left = 1500, Top = 40, Width = 800, Height = finalHeight } } }
            });
        }
        CheckRecord(bytes, new(1500, 40, 800, finalHeight));
    }

    private static byte[] Insert(int width = 800, int height = 200) => Open().InsertControl(
        new("", 2, "Line", "Slope", new(1500, 40, width, height)) { AllowDiagonalLines = true });

    [Fact]
    public void AStoredDiagonalCanMoveInEitherModeAndResizeOnlyWithOptIn()
    {
        var doc = ReportDocument.Open(Insert());
        var line = Line(doc);
        Assert.True(line.IsDiagonal);
        Assert.True(line.CanDrawDiagonal);
        Assert.False(line.Stroke!.Rising);
        var moved = line.Bounds with { Left = 1800, Top = 70 };
        CheckRecord(doc.SaveDesign(new() { Bounds = { [line.Id] = moved } }), moved);
        var size = moved with { Width = 500, Height = 100 };
        Assert.Contains("Only vertical or horizontal", Assert.Throws<ArgumentException>(() =>
            doc.SaveDesign(new() { Bounds = { [line.Id] = size } })).Message);
        CheckRecord(doc.SaveDesign(new() { AllowDiagonalLines = true, Bounds = { [line.Id] = size } }), size);
        Assert.Throws<ArgumentException>(() => doc.SetDrawingDestination(new(line.Id, 4, 10)));
        var straight = doc.SaveDesign(new() { Bounds = { [line.Id] = size with { Height = 0 } } });
        var back = Line(ReportDocument.Open(straight));
        Assert.False(back.IsDiagonal);
        Assert.Equal((2300, 70), (back.Endpoint!.X, back.Endpoint.Y));
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(1, 20, 20)]
    [InlineData(1, 60, 60)]
    [InlineData(3, 60, 0)]
    [InlineData(4, 20, 0)]
    public void DiagonalUsesTheLeftBorderAndRasThickness(int pattern, int requested, int written)
    {
        var doc = ReportDocument.Open(Insert(height: 0));
        var line = Line(doc);
        var bounds = line.Bounds with { Height = 200 };
        var style = new DrawingStyle(pattern, requested, "#C04000", null);
        var bytes = doc.SaveDesign(new() { AllowDiagonalLines = true,
            Bounds = { [line.Id] = bounds }, DrawingStyles = { [line.Id] = style } });
        CheckRecord(bytes, bounds, (byte)pattern);
        Assert.Equal(style with { WidthTwips = written }, Line(ReportDocument.Open(bytes)).DrawingStyle);
        var styled = ReportDocument.Open(doc.SaveDesign(new() { DrawingStyles = { [line.Id] = style } }));
        var converted = styled.SaveDesign(new() { AllowDiagonalLines = true, Bounds = { [line.Id] = bounds } });
        Assert.Equal(Payload(bytes), Payload(converted));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void AHiddenOrDoubleStrokeCannotBecomeDiagonal(int pattern)
    {
        var doc = ReportDocument.Open(Insert());
        var line = Line(doc);
        var style = line.DrawingStyle! with { Pattern = pattern };
        Assert.Contains("Single, Dashed or Dotted", Assert.Throws<ArgumentException>(() =>
            doc.SaveDesign(new() { DrawingStyles = { [line.Id] = style } })).Message);
        var straight = ReportDocument.Open(Insert(height: 0));
        Assert.Throws<ArgumentException>(() => straight.SaveDesign(new() { AllowDiagonalLines = true,
            Bounds = { [line.Id] = line.Bounds }, DrawingStyles = { [line.Id] = style } }));
        Assert.False(Line(ReportDocument.Open(doc.SaveDesign(new() {
            Bounds = { [line.Id] = line.Bounds with { Width = 0 } }, DrawingStyles = { [line.Id] = style }
        }))).IsDiagonal);
    }

    [Theory]
    [InlineData(-800, 200)]
    [InlineData(800, -200)]
    [InlineData(-800, -200)]
    public void SignedSizesAreNeverMirrored(int width, int height)
    {
        Assert.Contains("top left to bottom right", Assert.Throws<ArgumentException>(() => Insert(width, height)).Message);
        var doc = ReportDocument.Open(Insert());
        Assert.Contains("top left to bottom right", Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() {
            AllowDiagonalLines = true, Bounds = { [Line(doc).Id] = new(1500, 40, width, height) }
        })).Message);
    }

    [Theory]
    [InlineData(2, 2, false, false)]
    [InlineData(2, 0, true, true)]
    [InlineData(4, 0, false, true)]
    [InlineData(4, 1, false, false)]
    public void OnlyKnownSameSectionRecordsCanBeResized(int section, int word, bool extend, bool diagonal)
    {
        var original = SpanningDrawingRecordTests.SetTail(Insert(), "Slope", section, 1500, 240, 200, 800, word, extend);
        var doc = ReportDocument.Open(original);
        var line = Line(doc);
        Assert.Equal(diagonal, line.IsDiagonal);
        Assert.False(line.CanDrawDiagonal);
        Assert.Equal(original, doc.SaveDesign(new()));
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { AllowDiagonalLines = true,
            Bounds = { [line.Id] = line.Bounds with { Width = 500, Height = 200 } } }));
    }

    [Fact]
    public void FormatObjectUsesTheSameGeometryAndStyleRules()
    {
        var doc = ReportDocument.Open(Insert(height: 0));
        var target = new FormatTarget("", Line(doc).FormatIndex!.Value);
        var change = new ObjectFormatChange(target, [new("Height", "200"), new("StrokePattern", "3"), new("StrokeWidth", "40")]);
        Assert.Contains("Only vertical or horizontal", Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(change)).Message);
        var result = doc.SetObjectFormat(change with { AllowDiagonalLines = true });
        CheckRecord(result, new(1500, 40, 800, 200), 3);
        var after = ReportDocument.Open(result);
        Assert.Equal(0, Line(after).DrawingStyle!.WidthTwips);
        var choices = after.InspectFormat(target).Properties.Single(p => p.Key == "StrokePattern").Choices;
        Assert.Equal(new[] { "1", "3", "4" }, choices!.Select(c => c.Value));
    }

    [Fact]
    public void EditingAnEmbeddedReportLeavesTheParentFreeOfDiagonals()
    {
        var parent = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "Child", new(50, 50, 2000, 800)) { CreateSubreport = true, ReportName = "Details" });
        var doc = ReportDocument.Open(parent);
        var child = Assert.Single(doc.Layout.Subreports).Id;
        var bytes = doc.InsertControl(new(child, 0, "Line", "Slope", new(50, 50, 600, 160)) { AllowDiagonalLines = true });
        var layout = ReportDocument.Open(bytes).Layout;
        Assert.DoesNotContain(layout.Sections.SelectMany(s => s.Objects), o => o.IsDiagonal);
        Assert.Single(Assert.Single(layout.Subreports).Layout.Sections.SelectMany(s => s.Objects), o => o.IsDiagonal);
    }

    [Fact]
    public void DeletingAnUnrelatedControlRetainsAnAcceptedDiagonalSize()
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Insert(height: 0)).InsertControl(
            new("", 2, "Text", "Temp", new(500, 10, 200, 120), "Label")));
        var other = doc.Layout.Sections[2].Objects.Single(o => o.Name == "Temp");
        var changes = new DesignChanges { AllowDiagonalLines = true, Bounds = { [Line(doc).Id] = new(1500, 40, 800, 200) } };
        var saved = new NativeEdit(doc.Layout.Revision!, changes, DeleteControl: other.Id).Apply(doc);
        CheckRecord(saved, new(1500, 40, 800, 200));
        Assert.DoesNotContain(ReportDocument.Open(saved).Layout.Sections[2].Objects, o => o.Name == "Temp");
    }

    [Fact]
    public async Task TheAuthoredLinePrintsAtBothSp40GroupPositions()
    {
        using var rows = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerGroups.json")));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(Insert(), rows.RootElement)).Pdf);
        var page = Assert.Single(pdf.GetPages());
        var strokes = page.Paths.Where(p => p.IsStroked).Select(p => p.GetBoundingRectangle())
            .Where(r => r.HasValue && Math.Abs(r.Value.Left - 111) < .01)
            .Select(r => (Math.Round(r!.Value.Right, 1), Math.Round(page.Height - r.Value.Top, 1),
                Math.Round(page.Height - r.Value.Bottom, 1))).Order().ToArray();
        Assert.Equal(new[] { (151d, 84.1, 94.1), (151d, 126.1, 136.1) }, strokes);
    }

    // The SP40 V1c record in R-042 reads width from 158 and bottom from 169, and stores right = left.
    private static void CheckRecord(byte[] bytes, ObjectBounds bounds, byte pattern = 1)
    {
        var records = TslvReader.ReadAll(Payload(bytes));
        int at = records.FindIndex(r => r.Tag == 170 &&
            r.ParseChildren()[0].ParseChildren()[0].ReadMutf8String(16, out _) == "Slope");
        var wrapper = records[at];
        var drawing = wrapper.ParseChildren()[0];
        var header = drawing.ParseChildren()[0];
        Assert.Equal((bounds.Width, bounds.Height),
            (BinaryPrimitives.ReadInt32BigEndian(header.Data), BinaryPrimitives.ReadInt32BigEndian(header.Data.AsSpan(4))));
        Assert.Equal(190, records[at + 1].Tag);
        Assert.Equal((bounds.Left, bounds.Top), ((int)records[at + 1].ReadInt16BE(0), (int)records[at + 1].ReadInt16BE(2)));
        Assert.Equal(new byte[] { 0, 0 }, wrapper.Data[(8 + drawing.Data.Length)..]);
        Assert.Equal((byte[])[0, 2, ..NativeShapeGeometry.Coordinate(bounds.Left),
            ..NativeShapeGeometry.Coordinate(bounds.Top + bounds.Height), 0, 0], drawing.Data[(8 + header.Data.Length)..]);
        var edge = records.Skip(at + 1).TakeWhile(r => r.Tag != 171).Single(r => r.Tag == 237).ParseChildren()[0];
        Assert.Equal(new byte[] { pattern, 0, 0, 0 }, edge.Data[..4]);
        var reopened = ReportDocument.Open(bytes);
        Assert.Equal(bounds, Line(reopened).Bounds);
        Assert.Equal(bytes, reopened.SaveDesign(new()));
    }
}
