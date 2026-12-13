using System.Text.Json;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class FlatBoxPrintTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static byte[] Design(int left, int top, int width, int height, DrawingStyle? style = null,
        bool extend = false)
    {
        var report = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        var withBox = report.InsertControl(new("", 2, "Box", "Divider", new(left, top, 480, 80)));
        var doc = ReportDocument.Open(withBox);
        var id = doc.Layout.Sections[2].Objects.Single(o => o.Name == "Divider").Id;
        var styled = doc.SaveDesign(new() { DrawingStyles = { [id] = style ?? new(1, 20, "#000080", null) } });
        return SpanningDrawingRecordTests.SetTail(styled, "Divider", 2, left + width, top + height, height, width, extend: extend);
    }

    // The inked extents in SP40 Sap-zero-box-height and Sap-zero-box-width
    // include both horizontal borders or the projecting vertical caps.
    [Theory]
    [InlineData(3000, 100, 480, 0, 186, 86.1, 24, 2)]
    [InlineData(3000, 40, 0, 160, 185.5, 83.6, 1, 9)]
    [InlineData(2600, 60, 700, 0, 166, 84.1, 35, 2)]
    [InlineData(4100, 60, 0, 100, 240.5, 84.6, 1, 6)]
    public async Task SolidFlatBoxPrintsOnEachOccurrenceOfItsSection(int left, int top, int width, int height,
        double x, double y, double w, double h)
    {
        byte[] design = Design(left, top, width, height);
        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var output = await PrintedReport.RenderAsync(design, rows.RootElement);
        using var pdf = PdfDocument.Open(output.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var marks = page.Paths.Where(p => p.IsFilled && p.FillColor != null && Navy(p.FillColor.ToRGBValues()))
            .Select(p => p.GetBoundingRectangle()!.Value).OrderByDescending(p => p.Top).ToArray();
        Assert.Equal(2, marks.Length);
        for (int i = 0; i < marks.Length; i++)
        {
            var mark = marks[i];
            Assert.Equal(x, mark.Left, 1);
            Assert.Equal(y + 42 * i, page.Height - mark.Top, 1);
            Assert.Equal(w, mark.Width, 1);
            Assert.Equal(h, mark.Height, 1);
        }

        var reopened = ReportDocument.Open(design);
        var shape = reopened.Layout.Sections[2].Objects.Single(o => o.Name == "Divider");
        Assert.Equal("Box", shape.Kind);
        Assert.Equal((left, top, width, height), (shape.Bounds.Left, shape.Bounds.Top, shape.Bounds.Width, shape.Bounds.Height));
        Assert.Equal(design, reopened.SaveDesign(new()));
    }

    [Fact]
    public void APointDoesNotAcquireAVisibleMark()
    {
        byte[] design = Design(3000, 60, 0, 0);
        var parsed = RptParser.Parse(new MemoryStream(design));
        NativeShapeModel.ApplyForPrint(parsed, design);
        Assert.DoesNotContain(parsed.Report!.Sections.SelectMany(s => s.Objects).OfType<BoxObject>(),
            b => b.Format.BackColor == "#000080" || b.Format.BorderColor == "#000080");
    }

    private static bool Navy((double R, double G, double B) c) =>
        c.R < .001 && c.G < .001 && Math.Abs(c.B * 255 - 128) < 1;

    [Theory]
    [InlineData(0, 100, 0, 20, null, false)]
    [InlineData(400, 0, 1, 0, null, false)]
    [InlineData(0, 100, 3, 20, null, false)]
    [InlineData(400, 0, 4, 20, null, false)]
    [InlineData(400, 0, 1, 40, null, false)]
    [InlineData(0, 100, 1, 20, "#ED7777", false)]
    [InlineData(400, 0, 1, 20, null, true)]
    [InlineData(400, 100, 1, 20, null, false)]
    public void OtherBoxesKeepTheirGeometryAndStyle(int width, int height, int pattern, int thickness,
        string? fill, bool extend)
    {
        var design = Design(3000, 60, width, height, new(pattern, thickness, "#000080", fill), extend);
        var parsed = RptParser.Parse(new MemoryStream(design));
        var box = Assert.Single(parsed.Report!.Sections.SelectMany(s => s.Objects).OfType<BoxObject>(), o => o.Bounds.Left == 3000);
        var format = box.Format;
        NativeShapeModel.ApplyForPrint(parsed, design);
        Assert.Equal((3000, 60, width, height), (box.Bounds.Left, box.Bounds.Top, box.Bounds.Width, box.Bounds.Height));
        Assert.Equal(format, box.Format);
    }

    [Theory]
    [InlineData(0, 60, 0, 120)]
    [InlineData(3000, 0, 480, 0)]
    [InlineData(3000, 60, 10, 0)]
    [InlineData(3000, 60, 0, 240)]
    public void UnmeasuredEdgesDoNotExpandTheSection(int left, int top, int width, int height)
    {
        var design = Design(left, top, width, height);
        var parsed = RptParser.Parse(new MemoryStream(design));
        var box = Assert.Single(parsed.Report!.Sections.SelectMany(s => s.Objects).OfType<BoxObject>(),
            o => o.Bounds.Left == left && o.Bounds.Top == top && o.Format.BorderColor == "#000080");
        var bounds = box.Bounds;
        NativeShapeModel.ApplyForPrint(parsed, design);
        Assert.Equal(bounds, box.Bounds);
        Assert.Null(box.Format.BackColor);
    }
}
