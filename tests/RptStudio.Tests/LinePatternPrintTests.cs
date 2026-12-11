using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Core;
using Xunit;

namespace RptStudio.Tests;

// R-055. Expected strokes come from the SP40 prints of the R-042 probe on disk, under
// /home/thirdeye/pm-handoffs/rptstudio/evidence/R-042/probe/ (sap/<case>/sap-input.pdf, also eng-saved.pdf and
// ras-saved.pdf). There SP40 strokes a dashed line at PDF width 0 with dash [11 5] and a dotted line at width 0
// with [1 3], phase 0, butt caps (J 0), whatever width the line stores: an upright line in sap/S8d and sap/S8e,
// a diagonal one in sap/V8d, V8e, V8rd (stored width 0), V8ro (0) and check/sap/X-dash60, X-dot60 (60). The
// upright dashed line is stroked on its left edge: S8d's VLocal, Left 4800 twips, at x 276 = 36 pt margin + 240 pt.
// The reports here are made in code.
public sealed class LinePatternPrintTests
{
    private const string Red = "#FF0000";

    [Theory]
    [InlineData(3, 20, new[] { 11.0, 5.0 })]   // sap/S8d/sap-input.pdf
    [InlineData(4, 20, new[] { 1.0, 3.0 })]    // sap/S8e/sap-input.pdf
    [InlineData(3, 60, new[] { 11.0, 5.0 })]   // check/sap/X-dash60/sap-input.pdf
    [InlineData(4, 60, new[] { 1.0, 3.0 })]    // check/sap/X-dot60/sap-input.pdf
    [InlineData(3, 0, new[] { 11.0, 5.0 })]    // sap/V8rd/sap-input.pdf: RAS writes width 0 for a dash
    [InlineData(4, 0, new[] { 1.0, 3.0 })]     // sap/V8ro/sap-input.pdf
    public async Task AnUprightDashedOrDottedLinePrintsAsSp40Does(int pattern, int width, double[] dash)
    {
        var template = Report(("Report header", new ObjectBounds(4800, 40, 0, 160), pattern, width));
        var line = Assert.Single(await Strokes(template, Red));
        AssertSp40Stroke(line, dash);
        var bounds = line.GetBoundingRectangle()!.Value;
        Assert.Equal(LeftMargin(template) + 240, bounds.Left, 3);
        Assert.Equal(bounds.Left, bounds.Right, 3);
        Assert.Equal(8, bounds.Height, 3);
    }

    // SP40 gives a diagonal line the stroke it gives an upright one (sap/V8d and sap/S8d, sap/V8e and sap/S8e).
    // No SP40 print of a dashed horizontal line is on disk: the line keeps main's place, half its stored width
    // below its top (R-055 Known gap).
    [Theory]
    [InlineData(3, new[] { 11.0, 5.0 })]       // sap/V8d/sap-input.pdf, sap/S8d/sap-input.pdf
    [InlineData(4, new[] { 1.0, 3.0 })]        // sap/V8e/sap-input.pdf, sap/S8e/sap-input.pdf
    public async Task AHorizontalDashedOrDottedLineTakesTheSameStroke(int pattern, double[] dash)
    {
        var template = Report(("Details", new ObjectBounds(1000, 100, 2000, 0), pattern, 20));
        var line = Assert.Single(await Strokes(template, Red));
        AssertSp40Stroke(line, dash);
        var bounds = line.GetBoundingRectangle()!.Value;
        Assert.Equal(100, bounds.Width, 3);
        Assert.Equal(0, bounds.Height, 3);
    }

    [Fact]
    public async Task ADashedLineInASubreportPrintsAsSp40Does()  // sap/S8d/sap-input.pdf
    {
        var document = ReportDocument.Open(ControlTests.Fixture());
        var child = Assert.Single(document.Layout.Subreports);
        document = ReportDocument.Open(document.InsertControl(new(child.Id, 0, "Line", "ChildRule", new(600, 20, 0, 160))));
        var rule = document.Layout.Subreports.Single().Layout.Sections[0].Objects.Single(o => o.Name == "ChildRule");
        var template = document.SaveDesign(new() { DrawingStyles = { [rule.Id] = new(3, 20, Red, null) } });
        using var data = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PrintPreview.json")));
        var strokes = await Strokes(template, Red, data.RootElement);
        Assert.NotEmpty(strokes);
        Assert.All(strokes, line => AssertSp40Stroke(line, [11, 5]));
    }

    // A solid line keeps its stroke, and the dashed line beside it does not change it.
    [Fact]
    public async Task ASolidLineKeepsItsStoredWidthBesideADashedOne()
    {
        var template = Report(
            ("Report header", new ObjectBounds(4800, 40, 0, 160), 3, 20),
            ("Report header", new ObjectBounds(6000, 40, 0, 160), 1, 20));
        var lines = await Strokes(template, Red);
        Assert.Equal(2, lines.Count);
        var solid = Assert.Single(lines, l => l.LineDashPattern is not { Array.Count: > 0 });
        Assert.Equal(1, solid.LineWidth, 3);
        AssertSp40Stroke(Assert.Single(lines, l => l != solid), [11, 5]);
    }

    // No SP40 print of a dashed or dotted box is on disk (R-055 Known gap): a box keeps main's stroke, the
    // engine's dash at its stored width, also beside a dashed line.
    [Theory]
    [InlineData(3, new[] { 6.0, 3.0 })]
    [InlineData(4, new[] { 1.0, 3.0 })]
    public async Task ADashedOrDottedBoxKeepsMainsStroke(int pattern, double[] dash)
    {
        var template = Report(
            ("Report header", new ObjectBounds(4800, 40, 0, 160), 3, 20),
            ("Report header", new ObjectBounds(1000, 20, 1200, 180), pattern, 20));
        var edges = await Strokes(template, "#0000FF");
        Assert.Equal(4, edges.Count);
        Assert.All(edges, edge =>
        {
            Assert.Equal(1, edge.LineWidth, 3);
            Assert.Equal(dash, edge.LineDashPattern!.Value.Array);
        });
    }

    [Fact]
    public async Task TheRewrittenPdfKeepsItsCrossReferenceTableExact()
    {
        var template = Report(("Report header", new ObjectBounds(4800, 40, 0, 160), 3, 20));
        var printed = await PrintedReport.RenderAsync(template, JsonSerializer.SerializeToElement(new { }));
        using (var pdf = PdfDocument.Open(printed.Pdf))
            AssertSp40Stroke(Assert.Single(pdf.GetPage(1).Paths, p => p.IsStroked), [11, 5]);  // sap/S8d/sap-input.pdf
        string text = Encoding.Latin1.GetString(printed.Pdf);
        int xref = int.Parse(Regex.Match(text, @"startxref\n(\d+)\n%%EOF\z").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.StartsWith("xref\n", text[xref..]);
        var entries = Regex.Matches(text[xref..], @"(\d{10}) 00000 n ").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        Assert.NotEmpty(entries);
        for (int i = 0; i < entries.Length; i++)
            Assert.StartsWith($"{i + 1} 0 obj\n", text[entries[i]..]);

        // A PDF with no marked stroke is returned as it is.
        var solid = Report(("Report header", new ObjectBounds(4800, 40, 0, 160), 1, 20));
        var plain = (await PrintedReport.RenderAsync(solid, JsonSerializer.SerializeToElement(new { }))).Pdf;
        Assert.Same(plain, PrintLinePatterns.Stroke(plain));
    }

    private static void AssertSp40Stroke(PdfPath line, double[] dash)
    {
        Assert.Equal(0, line.LineWidth);
        Assert.Equal(dash, line.LineDashPattern!.Value.Array);
        Assert.Equal(0, line.LineDashPattern!.Value.Phase);
        Assert.Equal(LineCapStyle.Butt, line.LineCapStyle);
    }

    // A blank report with red lines and blue boxes of the given patterns and widths.
    private static byte[] Report(params (string Band, ObjectBounds Bounds, int Pattern, int Width)[] drawings)
    {
        var document = ReportDocument.Open(ReportDocument.CreateBlank());
        for (int i = 0; i < drawings.Length; i++)
        {
            var (band, bounds, _, _) = drawings[i];
            int section = document.Layout.Sections.ToList().FindIndex(s => s.Name == band);
            string kind = bounds.Width > 0 && bounds.Height > 0 ? "Box" : "Line";
            document = ReportDocument.Open(document.InsertControl(new("", section, kind, $"Drawing{i + 1}", bounds)));
        }
        var changes = new DesignChanges();
        for (int i = 0; i < drawings.Length; i++)
        {
            string name = $"Drawing{i + 1}";
            var drawing = document.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
            changes.DrawingStyles[drawing.Id] = new(drawings[i].Pattern, drawings[i].Width, drawing.Kind == "Box" ? "#0000FF" : Red, null);
        }
        return document.SaveDesign(changes);
    }

    private static async Task<List<PdfPath>> Strokes(byte[] template, string color, JsonElement data = default)
    {
        if (data.ValueKind == JsonValueKind.Undefined) data = JsonSerializer.SerializeToElement(new { });
        var printed = await PrintedReport.RenderAsync(template, data);
        using var pdf = PdfDocument.Open(printed.Pdf);
        int rgb = Convert.ToInt32(color[1..], 16);
        return pdf.GetPages().SelectMany(p => p.Paths).Where(p => p.IsStroked && p.StrokeColor != null && Rgb(p.StrokeColor.ToRGBValues()) == rgb).ToList();
    }

    private static int Rgb((double R, double G, double B) c) =>
        (int)Math.Round(c.R * 255) << 16 | (int)Math.Round(c.G * 255) << 8 | (int)Math.Round(c.B * 255);

    private static double LeftMargin(byte[] template)
    {
        using var input = new MemoryStream(template);
        return RptParser.Parse(input).Report!.Page.LeftMarginTwips / 20.0;
    }
}
