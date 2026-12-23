using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Core;
using Xunit;

namespace RptStudio.Tests;

// In archived SP40 prints of the original and resaved reports, a dashed line
// has PDF width 0 with dash [11 5] and a dotted line has width 0
// with [1 3], phase 0, butt caps (J 0), whatever width the line stores: an upright line in sap/S8d and sap/S8e,
// a diagonal one in sap/V8d, V8e, V8rd (stored width 0), V8ro (0) and check/sap/X-dash60, X-dot60 (60). The
// upright dashed line is stroked on its left edge: S8d's VLocal, Left 4800 twips, at x 276 = 36 pt margin + 240 pt.
// The reports here are made in code.
public sealed class LinePatternPrintTests
{
    [Fact]
    public void RecompressingMarkedStrokesCanGrowTheFinalPdfPastItsBudget()
    {
        // These two similar dash settings initially compress together. Replacing the first
        // marker with a hairline makes the compressed stream longer despite the shorter text.
        using var packed = new MemoryStream();
        using (var stream = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            stream.Write("q\n0.028 w\n[6 3] 0 d\n5 5 m 50 0 l S\n0.028 w\n[6 3] 0 d 5 5 m 50 0 l S\nQ\n"u8);
        using var pdf = new MemoryStream();
        pdf.Write("%PDF-1.4\n"u8);
        long page = pdf.Position;
        pdf.Write("1 0 obj\n<< /Type /Page /Contents 2 0 R >>\nendobj\n"u8);
        long streamStart = pdf.Position;
        pdf.Write(Encoding.ASCII.GetBytes(FormattableString.Invariant($"2 0 obj\n<< /Filter /FlateDecode /Length {packed.Length} >>\nstream\n")));
        pdf.Write(packed.ToArray());
        pdf.Write("\nendstream\nendobj\n"u8);
        pdf.Write(Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"xref\n0 3\n0000000000 65535 f \n{page:D10} 00000 n \n{streamStart:D10} 00000 n \ntrailer\n<< /Size 3 >>\nstartxref\n{pdf.Position}\n%%EOF")));
        int originalSize = (int)pdf.Length;
        var rewritten = ModelPrinter.FinishPdf(pdf, true, PrintedReport.MaxPdfSize);
        Assert.True(rewritten.Length > originalSize);
        Assert.Equal(pdf.ToArray(), ModelPrinter.FinishPdf(pdf, false, originalSize));
        Assert.Throws<InvalidDataException>(() => ModelPrinter.FinishPdf(pdf, false, originalSize - 1));
        Assert.Equal(rewritten, ModelPrinter.FinishPdf(pdf, true, rewritten.Length));
        Assert.Throws<InvalidDataException>(() => ModelPrinter.FinishPdf(pdf, true, originalSize));
    }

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

    // R-042 V1c, V5e and V8. A stored line runs down and to the right, from the actual
    // placement, even if the tail disagrees with the stored height.
    [Theory]
    [InlineData(1, 0, 800, 240)]
    [InlineData(1, 20, 800, 140)]
    [InlineData(1, 60, 800, 240)]
    [InlineData(1, 20, 100, 240)]
    [InlineData(2, 20, 800, 240)]
    [InlineData(3, 60, 800, 240)]
    [InlineData(4, 0, 800, 240)]
    public async Task AStoredDiagonalKeepsItsDirectionColorAndStroke(int pattern, int thickness, int width, int bottom)
    {
        var upright = Report(("Report header", new ObjectBounds(1500, 40, 0, 200), pattern, thickness));
        var template = SpanningDrawingRecordTests.SetTail(upright, "Drawing1", 0, 1500, bottom, 200, width);
        var path = Assert.Single(await Strokes(template, Red));
        var segment = Assert.Single(Assert.Single(path).Commands.OfType<PdfSubpath.Line>());
        Assert.Equal(LeftMargin(template) + 75, segment.From.X, 2);
        Assert.Equal(width / 20.0, segment.To.X - segment.From.X, 2);
        Assert.Equal((bottom - 40) / 20.0, segment.From.Y - segment.To.Y, 2);
        if (pattern is 3 or 4) AssertSp40Stroke(path, pattern == 3 ? [11, 5] : [1, 3]);
        else
        {
            Assert.Equal(thickness / 20.0, path.LineWidth, 2);
            Assert.True(path.LineDashPattern is not { Array.Count: > 0 });
        }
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

    // R-054. SP40 prints nothing for a line with no pattern (style 0). RAS stores such a line with all four
    // border edges 0 (review-141-4b0d128/verify-print-vs-main-and-sap-1/style0-readbacks.txt; the records are in
    // review-141-676fdb5/native-format-vs-sap/compare-move.txt and compare-style.txt, edges=00000000), and
    // sp40-ras-edits-all-strokes.txt in the first folder holds no stroke in the colour of any of them. The
    // designer reads pattern 0 for the same record, so the two agree.
    [Theory]
    [InlineData("Report header", 4800, 40, 0, 160, 20)]  // upright: R_move M_V (#FFFF00), GroupGuide (#C000A0)
    [InlineData("Report header", 4800, 40, 0, 160, 40)]  // upright, width 40: R_style GroupGuide, M_VS (#804000)
    [InlineData("Details", 1000, 100, 2000, 0, 20)]      // level: R_move S_A3 (#0000FF)
    public async Task ALineWithNoPatternPrintsNothing(string band, int left, int top, int width, int height, int thickness)
    {
        var template = Report((band, new ObjectBounds(left, top, width, height), 0, thickness));
        Assert.Equal(0, Drawing(template).DrawingStyle!.Pattern);
        Assert.Empty(await AllStrokes(template));
    }

    // S_HS (#FF0000) and S_HSS (#00FF00) have a width and end in the group footer, kind word 0. With style 1
    // SP40 prints S_HS as a diagonal (R_end: 136,87.1 to 186,114.1); with style 0 (R_move, R_style), nothing.
    [Fact]
    public async Task ALineWithNoPatternThatEndsInALaterSectionPrintsNothing()
    {
        var level = Report(("Report header", new ObjectBounds(1440, 120, 1000, 0), 0, 20));
        var template = SpanningDrawingRecordTests.SetTail(level, "Drawing1", 2, 1440, 120, 0, word: 0);
        Assert.Equal((0, 2), (Drawing(template).DrawingStyle!.Pattern, Drawing(template).Stroke!.EndSection));
        Assert.Empty(await AllStrokes(template));
    }

    // A solid and a dashed line beside a line with no pattern keep their strokes.
    [Fact]
    public async Task ASolidAndADashedLineBesideALineWithNoPatternStillPrint()
    {
        var template = Report(
            ("Report header", new ObjectBounds(4800, 40, 0, 160), 0, 20),
            ("Report header", new ObjectBounds(6000, 40, 0, 160), 1, 20),
            ("Report header", new ObjectBounds(7200, 40, 0, 160), 3, 20));
        var lines = await AllStrokes(template);
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line => Assert.Equal(0xFF0000, Describe(line).Rgb));
        var solid = Assert.Single(lines, l => l.LineDashPattern is not { Array.Count: > 0 });
        Assert.Equal(1, solid.LineWidth, 3);
        Assert.Equal(LeftMargin(template) + 300.5, solid.GetBoundingRectangle()!.Value.Left, 3);
        AssertSp40Stroke(Assert.Single(lines, l => l != solid), [11, 5]);  // sap/S8d/sap-input.pdf
    }

    [Fact]
    public async Task AStoredDiagonalKeepsItsShapeInBothCopiesOfAChildReport()
    {
        var template = SpanningDrawingRecordTests.SetTail(Fixture("EmbeddedGroupDrawings.rpt"), "GroupGuide",
            2, 720, 240, 200, 800, 0, scope: "Subdocument 7");
        using var input = new MemoryStream(template);
        var scope = PrintData.ScopedSubreports(RptParser.Parse(input).Report!).Select(s => s.Scope).Distinct().Single();
        var json = JsonNode.Parse(Fixture("EmbeddedGroupDrawings.json"))!.AsObject();
        json["subreports"] = new JsonObject { [scope] = json["subreports"]!["WideGroups"]!.DeepClone() };
        var guides = await Strokes(template, "#C000A0", JsonSerializer.SerializeToElement(json));
        foreach (double left in new[] { 72.0, 322.0 })
            Assert.Contains(guides, guide => Math.Abs(guide.GetBoundingRectangle()!.Value.Left - left) < .1);
        Assert.All(guides, guide =>
        {
            var line = Assert.Single(Assert.Single(guide).Commands.OfType<PdfSubpath.Line>());
            Assert.Equal(40, line.To.X - line.From.X, 2);
            Assert.Equal(10, line.From.Y - line.To.Y, 2);
        });
    }

    // GroupGuide is style 0 in R_move, R_resize and R_style, and in R-006 Guide3, whose SP40 print strokes only
    // the group frames (#1870B8). Here it is the guide of a subreport placed twice, with the data of each placement
    // given by its scope, so the print works on a copy of the report (SubreportCompanions). The guide prints
    // nothing in either placement; everything else prints as before.
    [Fact]
    public async Task AGroupGuideWithNoPatternPrintsNothingInACopiedSubreport()
    {
        var native = ReportDocument.Open(Fixture("EmbeddedGroupDrawings.rpt"));
        var guide = native.Layout.Subreports.Single().Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupGuide");
        var edited = native.SaveDesign(new() { DrawingStyles = { [guide.Id] = guide.DrawingStyle! with { Pattern = 0 } } });
        string scope;
        using (var input = new MemoryStream(edited))
            scope = PrintData.ScopedSubreports(RptParser.Parse(input).Report!).Select(s => s.Scope).Distinct().Single();
        var json = JsonNode.Parse(Fixture("EmbeddedGroupDrawings.json"))!.AsObject();
        json["subreports"] = new JsonObject { [scope] = json["subreports"]!["WideGroups"]!.DeepClone() };
        var data = JsonSerializer.SerializeToElement(json);
        var before = (await AllStrokes(Fixture("EmbeddedGroupDrawings.rpt"), data)).Select(Describe).ToList();
        var after = (await AllStrokes(edited, data)).Select(Describe).ToList();
        Assert.Contains(before, p => p.Rgb == 0xC000A0);
        Assert.Contains(after, p => p.Rgb == 0x1870B8);
        Assert.Equal(before.Where(p => p.Rgb != 0xC000A0), after);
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
        int rgb = Convert.ToInt32(color[1..], 16);
        return (await AllStrokes(template, data)).Where(p => p.StrokeColor != null && Rgb(p.StrokeColor.ToRGBValues()) == rgb).ToList();
    }

    // Every stroked path of the print, whatever its colour.
    private static async Task<List<PdfPath>> AllStrokes(byte[] template, JsonElement data = default)
    {
        if (data.ValueKind == JsonValueKind.Undefined) data = JsonSerializer.SerializeToElement(new { });
        var printed = await PrintedReport.RenderAsync(template, data);
        using var pdf = PdfDocument.Open(printed.Pdf);
        return pdf.GetPages().SelectMany(p => p.Paths).Where(p => p.IsStroked).ToList();
    }

    private static (int Rgb, double Width, double Left, double Top, double Right, double Bottom) Describe(PdfPath path)
    {
        var box = path.GetBoundingRectangle()!.Value;
        return (path.StrokeColor == null ? -1 : Rgb(path.StrokeColor.ToRGBValues()), Math.Round(path.LineWidth, 3),
            Math.Round(box.Left, 2), Math.Round(box.Top, 2), Math.Round(box.Right, 2), Math.Round(box.Bottom, 2));
    }

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static LayoutObject Drawing(byte[] template) =>
        ReportDocument.Open(template).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Drawing1");

    private static int Rgb((double R, double G, double B) c) =>
        (int)Math.Round(c.R * 255) << 16 | (int)Math.Round(c.G * 255) << 8 | (int)Math.Round(c.B * 255);

    private static double LeftMargin(byte[] template)
    {
        using var input = new MemoryStream(template);
        var parsed = RptParser.Parse(input);
        DefaultPageMargins.Apply(parsed);
        return parsed.Report!.Page.LeftMarginTwips / 20.0;
    }
}
