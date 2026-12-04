using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class DrawingStyleTests
{
    private static byte[] Sample(string name = "GroupDrawings.rpt") =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static LayoutObject Find(ReportLayout layout, string name) =>
        layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);

    [Theory]
    [InlineData("GroupGuide", 4, null)]
    [InlineData("GroupFrame", 3, "#FFFFFF")]
    public void AStyleEditChangesOnlyTheAttributesOfTheSelectedNativeBorder(string name, int pattern, string? fill)
    {
        var original = Sample();
        var document = ReportDocument.Open(original);
        var shape = Find(document.Layout, name);
        var before = Assert.IsType<DrawingStyle>(shape.DrawingStyle);
        Assert.Equal(original, document.SaveDesign(new() { DrawingStyles = { [shape.Id] = before } }));
        var next = new DrawingStyle(pattern, 45, "#123456", fill);
        var saved = new NativeEdit(document.Layout.Revision!, new() { DrawingStyles = { [shape.Id] = next } }).Apply(document);
        var reopened = ReportDocument.Open(saved);
        var edited = Find(reopened.Layout, name);
        Assert.Equal(next, edited.DrawingStyle);
        Assert.Equal(shape.Endpoint, edited.Endpoint);
        Assert.Equal(shape.Stroke!.EndSection, edited.Stroke!.EndSection);
        Assert.Equal((pattern, 45, "#123456", fill), (edited.Stroke.Style, edited.Stroke.Twips, edited.Stroke.Color, edited.Background));

        var initial = TslvReader.ReadAll(Payload(original));
        var result = TslvReader.ReadAll(Payload(saved));
        Assert.Equal(initial.Select(r => r.Tag), result.Select(r => r.Tag));
        var (oldBorder, newBorder) = Assert.Single(initial.Zip(result), p => !p.First.Data.SequenceEqual(p.Second.Data));
        Assert.Equal(237, oldBorder.Tag);
        var oldChild = oldBorder.ParseChildren()[0];
        var newChild = newBorder.ParseChildren()[0];
        Assert.Equal(236, newChild.Tag);
        Assert.Equal(oldChild.Data[4..10], newChild.Data[4..10]);
        Assert.Equal(oldChild.Data[22..], newChild.Data[22..]);
        Assert.Equal(oldBorder.Data[(8 + oldChild.Data.Length)..], newBorder.Data[(8 + newChild.Data.Length)..]);
        Assert.Equal(new byte[] { 0x56, 0x34, 0x12 }, newChild.Data[11..14]);
        if (fill != null)
        {
            Assert.Equal(new byte[] { 0, 255, 255, 255 }, newChild.Data[14..18]);
            var clear = reopened.SaveDesign(new() { DrawingStyles = { [edited.Id] = next with { Fill = null } } });
            Assert.Null(Find(ReportDocument.Open(clear).Layout, name).DrawingStyle!.Fill);
        }
    }

    [Fact]
    public async Task EditedGroupFramePrintsItsNativeBorderAndFill()
    {
        var doc = ReportDocument.Open(Sample());
        var frame = Find(doc.Layout, "GroupFrame");
        var saved = doc.SaveDesign(new() { DrawingStyles = { [frame.Id] = new(1, 40, "#112233", "#445566") } });
        using var rows = JsonDocument.Parse(Sample("CustomerGroups.json"));
        var printed = await PrintedReport.RenderAsync(saved, rows.RootElement);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var paths = Assert.Single(pdf.GetPages()).Paths;
        Assert.Contains(paths, p => p.IsFilled && p.FillColor != null && Color(p.FillColor.ToRGBValues()) == 0x445566);
        Assert.Contains(paths, p => p.IsStroked && p.StrokeColor != null && Color(p.StrokeColor.ToRGBValues()) == 0x112233);
    }

    private static int Color((double R, double G, double B) rgb) =>
        (int)Math.Round(rgb.R * 255) << 16 | (int)Math.Round(rgb.G * 255) << 8 | (int)Math.Round(rgb.B * 255);

    [Fact]
    public void ChildStyleLeavesTheParentStreamUntouched()
    {
        var original = Sample("EmbeddedGroupDrawings.rpt");
        var doc = ReportDocument.Open(original);
        var box = Find(Assert.Single(doc.Layout.Subreports).Layout, "GroupFrame");
        var next = new DrawingStyle(3, 60, "#AA12BB", "#DDDDEE");
        var saved = doc.SaveDesign(new() { DrawingStyles = { [box.Id] = next } });
        Assert.Equal(StreamBytes(original), StreamBytes(saved));
        Assert.Equal(next, Find(Assert.Single(ReportDocument.Open(saved).Layout.Subreports).Layout, "GroupFrame").DrawingStyle);
    }

    [Fact]
    public void InvalidOrUnwritableDrawingEditsAreRejected()
    {
        var doc = ReportDocument.Open(Sample());
        var guide = Find(doc.Layout, "GroupGuide");
        var s = guide.DrawingStyle!;
        foreach (var invalid in new[] { s with { Pattern = 7 }, s with { WidthTwips = -1 }, s with { Color = "#ZZ1234" }, s with { Fill = "#FFFFFF" } })
            Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { DrawingStyles = { [guide.Id] = invalid } }));
        var noBorder = ReportDocument.Open(Sample("ComponentGallery.rpt"));
        var frame = Find(noBorder.Layout, "Frame");
        Assert.Null(frame.DrawingStyle);
        Assert.Throws<ArgumentException>(() => noBorder.SaveDesign(new() { DrawingStyles = { [frame.Id] = s } }));
    }
}
