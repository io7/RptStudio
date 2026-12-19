using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class DrawingStrokeOffsetTests
{
    private const int Red = 0xFF0000;
    private const int Green = 0x008000;
    private const int Blue = 0x0000FF;
    private const int Purple = 0x800080;
    private const int Orange = 0xFF8000;
    private const int Fill = 0xFFF2A6;

    private static ReportDefinition Parse(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return RptParser.Parse(stream).Report!;
    }

    private static async Task<PdfDocument> Print(ReportDefinition report)
    {
        var data = JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>() });
        var result = await ModelPrinter.RenderAsync(report, PrintData.Read(data, report), new HashSet<string>());
        Assert.Empty(result.Warnings);
        return PdfDocument.Open(result.Pdf);
    }

    [Fact]
    public async Task WideBoxFillsBothPageHeadersAndHasNoBorderAtTheirJoin()
    {
        var report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "WideShape.rpt"));
        using var data = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerGroups.json")));
        var result = await PrintedReport.RenderAsync(report, data.RootElement);
        using var pdf = PdfDocument.Open(result.Pdf);
        var page = pdf.GetPage(1);
        // The stored 340 and 300 twip parts meet at 82.1 pt. Only the two outside
        // horizontal edges carry a stroke, each centered half a point inside the fill.
        var fills = Filled(page, 0x5F3A1F).Select(r => Box(page, r)).OrderBy(r => r.Top).ToArray();
        Assert.Collection(fills,
            r => Assert.Equal((36.0, 2536.0, 65.1, 82.1), r),
            r => Assert.Equal((36.0, 2536.0, 82.1, 97.1), r));
        var edges = Stroked(page, 0x000000).Where(r => r.Width > 2000).Select(r => Box(page, r)).OrderBy(r => r.Top);
        Assert.Collection(edges,
            r => Assert.Equal((36.5, 2535.5, 65.6, 65.6), r),
            r => Assert.Equal((36.5, 2535.5, 96.6, 96.6), r));
    }

    [Fact]
    public async Task UprightLinesAndBoxesOffsetByHalfTheirPrintedWidthWhileFillsShadowsAndHairlinesStayOnBounds()
    {
        // SP40 R-006 / R-064 / R-070:
        // - Vertical solid lines shift +lw/2 in X (1pt -> +0.5pt, 2pt -> +1.0pt).
        // - Dashed hairline vertical lines (0 w in PDF) do not shift.
        // - Horizontal lines already sit at top + lw/2 (not double-shifted).
        // - Boxes inset lw/2 on every stroked edge (1pt -> 0.5pt, 2pt -> 1.0pt),
        //   while their fills and drop shadows keep the original un-inset box bounds.
        var report = Parse(ReportDocument.CreateBlank());
        var header = report.Sections.Single(s => s.Type == SectionType.ReportHeader);
        header.HeightTwips = 2000;
        // Blank report has 240-twip (12pt) left and top margins.
        header.Objects.Add(new LineObject
        {
            Name = "V1pt",
            Bounds = new(200, 100, 0, 400),
            Format = new ObjectFormat { BorderColor = "#FF0000", BorderWidthTwips = 20, BorderLeft = 1 }
        });
        header.Objects.Add(new LineObject
        {
            Name = "V2pt",
            Bounds = new(600, 100, 0, 400),
            Format = new ObjectFormat { BorderColor = "#008000", BorderWidthTwips = 40, BorderLeft = 1 }
        });
        header.Objects.Add(new LineObject
        {
            Name = "VDashed",
            Bounds = new(1000, 100, 0, 400),
            Format = new ObjectFormat { BorderColor = "#800080", BorderWidthTwips = 20, BorderLeft = 3 }
        });
        header.Objects.Add(new LineObject
        {
            Name = "H2pt",
            Bounds = new(200, 700, 800, 0),
            Format = new ObjectFormat { BorderColor = "#FF8000", BorderWidthTwips = 40, BorderTop = 1 }
        });
        header.Objects.Add(new BoxObject
        {
            Name = "FilledAndShadowed2ptBox",
            Bounds = new(1400, 100, 600, 400),
            Format = new ObjectFormat
            {
                BorderColor = "#0000FF",
                BackColor = "#FFF2A6",
                BorderWidthTwips = 40,
                BorderLeft = 1,
                BorderRight = 1,
                BorderTop = 1,
                BorderBottom = 1,
                DropShadow = true
            }
        });

        using var pdf = await Print(report);
        var page = Assert.Single(pdf.GetPages());

        // V1pt: left margin 12 + 10 = 22 -> stroked at 22.5, y = 17..37
        var v1 = Assert.Single(Stroked(page, Red));
        Assert.Equal((22.5, 22.5, 17.0, 37.0), Box(page, v1));

        // V2pt: 12 + 30 = 42 -> stroked at 43.0 (+1.0pt), y = 17..37
        var v2 = Assert.Single(Stroked(page, Green));
        Assert.Equal((43.0, 43.0, 17.0, 37.0), Box(page, v2));

        // VDashed: 12 + 50 = 62 -> 0 w hairline, stays at 62.0
        var vDash = Assert.Single(Stroked(page, Purple));
        Assert.Equal((62.0, 62.0, 17.0, 37.0), Box(page, vDash));

        // H2pt: 12 + 10..50 = 22..62, y = 12 + 35 + 1.0 = 48.0 (single shift from converter)
        var h2 = Assert.Single(Stroked(page, Orange));
        Assert.Equal((22.0, 62.0, 48.0, 48.0), Box(page, h2));

        // FilledAndShadowed2ptBox: bounds x=82..112, y=17..37 (W=30, H=20)
        // Fill keeps exact full bounds (82..112, 17..37).
        var fill = Assert.Single(Filled(page, Fill));
        Assert.Equal((82.0, 112.0, 17.0, 37.0), Box(page, fill));

        // Stroke is inset by 1.0pt on all four sides (83..111, 18..36).
        var edges = Stroked(page, Blue).Select(r => Box(page, r)).ToArray();
        Assert.Equal(4, edges.Length);
        Assert.Contains((83.0, 83.0, 18.0, 36.0), edges);
        Assert.Contains((111.0, 111.0, 18.0, 36.0), edges);
        Assert.Contains((83.0, 111.0, 18.0, 18.0), edges);
        Assert.Contains((83.0, 111.0, 36.0, 36.0), edges);

        // Drop shadow strips keep the converter's original un-inset box bounds (never shrunk by the 1pt stroke inset).
        var shadows = Filled(page, 0x000000).Select(r => Box(page, r)).ToArray();
        Assert.Equal(2, shadows.Length);
        Assert.Contains(shadows, s => Math.Abs(s.Left - 83.6) < 0.2 && Math.Abs(s.Top - 38.5) < 0.2);
        Assert.Contains(shadows, s => Math.Abs(s.Left - 113.5) < 0.2 && Math.Abs(s.Top - 18.6) < 0.2);
    }

    [Fact]
    public async Task Batch5DrawingRoundTripOverFillAndPageSeamPreservesRecordsPositionsOrderAndSp40Edges()
    {
        // Shared Batch 5 acceptance test (TEST-BATCHES.md):
        // Insert lines and a box over a coloured section fill, move, save and reopen; verify native
        // tag-253 records (#8150), historical horizontal EndsAtTop (#8152), SP40 paint order (#8133),
        // SP40 stroke offsets including the page seam (#8149), and multi-page diagonal continuation (#8153).
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt"));
        // Verify historical horizontal word-1 guide stays byte-identical on open+save and sets EndsAtTop.
        var initial = ReportDocument.Open(source);
        Assert.Equal(source, initial.SaveDesign(new()));
        Assert.True(initial.Layout.Sections[2].Objects.Single(o => o.Name == "GroupGuide").Stroke!.EndsAtTop);

        // Insert a vertical line, a horizontal line and a box in Group header 0, move them, save and reopen.
        byte[] report = initial.InsertControl(new("", 2, "Line", "BatchV", new(3000, 40, 0, 160)));
        report = ReportDocument.Open(report).InsertControl(new("", 2, "Line", "BatchH", new(3200, 80, 800, 0)));
        report = ReportDocument.Open(report).InsertControl(new("", 2, "Box", "BatchB", new(4200, 40, 600, 160)));
        var doc = ReportDocument.Open(report);
        var vId = doc.Layout.Sections[2].Objects.Single(o => o.Name == "BatchV").Id;
        var hId = doc.Layout.Sections[2].Objects.Single(o => o.Name == "BatchH").Id;
        var bId = doc.Layout.Sections[2].Objects.Single(o => o.Name == "BatchB").Id;
        report = doc.SaveDesign(new()
        {
            Bounds =
            {
                [vId] = new(3100, 40, 0, 160),
                [hId] = new(3300, 100, 800, 0),
                [bId] = new(4300, 40, 600, 160),
            }
        });
        // Span BatchV, BatchB and an m3-modes cross-section diagonal to Group footer 0 across a page seam.
        doc = ReportDocument.Open(report);
        report = doc.SetDrawingDestination(new(doc.Layout.Sections[2].Objects.Single(o => o.Name == "BatchV").Id, 4, 180));
        doc = ReportDocument.Open(report);
        report = doc.SetDrawingDestination(new(doc.Layout.Sections[2].Objects.Single(o => o.Name == "BatchB").Id, 4, 180));
        report = ReportDocument.Open(report).InsertControl(new("", 2, "Line", "BatchDiag", new(5200, 100, 200, 0)));
        report = SpanningDrawingRecordTests.SetTail(report, "BatchDiag", 4, 5200, 100, 0, word: 0);

        // Reopen and verify native tag-253 records and moved editor positions.
        var reopened = ReportDocument.Open(report);
        Assert.Equal(new ObjectBounds(3100, 40, 0, 140), reopened.Layout.Sections[2].Objects.Single(o => o.Name == "BatchV").Bounds);
        Assert.Equal(new ObjectBounds(3300, 100, 800, 0), reopened.Layout.Sections[2].Objects.Single(o => o.Name == "BatchH").Bounds);
        Assert.Equal(new ObjectBounds(4300, 40, 600, 140), reopened.Layout.Sections[2].Objects.Single(o => o.Name == "BatchB").Bounds);
        byte[] payload = NativeReportFixture.Payload(report);
        var records = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(payload);
        foreach (string name in new[] { "BatchV", "BatchH", "BatchB", "BatchDiag" })
        {
            var ctrl = ControlRecord.Read(payload, records, "").Single(c => c.Name == name);
            var tag253 = records.Skip(ctrl.Start + 1).Take(ctrl.End - ctrl.Start - 1).Single(r => r.Tag == 253);
            Assert.Equal(186, tag253.Data.Length);
            var tag252 = tag253.ParseChildren().Single(r => r.Tag == 252);
            Assert.Equal(66, tag252.Data.Length);
            Assert.Equal(0, tag252.Data[2]);
            Assert.EndsWith("Fit to box\0", System.Text.Encoding.ASCII.GetString(tag252.Data));
        }

        // Paint over a Details #E0E0E0 section fill across a page break (70 rows in one group) via native save + print.
        int detailsIndex = reopened.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        report = reopened.SetObjectFormat(new(new("", Section: detailsIndex), [new("SectionBackColor", "#E0E0E0")]));

        using var input = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerGroups.json")));
        var data = JsonSerializer.SerializeToElement(new { rows = Enumerable.Repeat(input.RootElement.GetProperty("rows")[0], 70) });
        var rendered = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(rendered.Warnings);
        using var pdf = PdfDocument.Open(rendered.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);

        var p1 = pdf.GetPage(1);
        var p2 = pdf.GetPage(2);
        // Layer order: Details #E0E0E0 fill < boxes < lines on both pages.
        foreach (var page in new[] { p1, p2 })
        {
            var paths = page.Paths.ToList();
            int lastGrey = paths.FindLastIndex(x => x.IsFilled && x.FillColor != null && ColorMatches(x.FillColor.ToRGBValues(), 0xE0E0E0));
            int lastBox = paths.FindLastIndex(x => x.IsStroked && x.StrokeColor != null && ColorMatches(x.StrokeColor.ToRGBValues(), 0x1870B8));
            int firstLine = paths.FindIndex(x => x.IsStroked && x.StrokeColor != null && ColorMatches(x.StrokeColor.ToRGBValues(), 0x000000)
                && x.GetBoundingRectangle() is { } r && Math.Abs(r.Left - 191.5) < 0.1);
            Assert.True(lastGrey >= 0 && lastBox > lastGrey && firstLine > lastBox, $"Page {page.Number} paint order mismatch.");
        }

        // Page seam SP40 edges (GroupDrawings left margin = 36pt):
        // BatchV (Left=3100 -> x=191 -> stroked at 191.5): p1 84.1..775.0, p2 52.1..GF
        Assert.Contains(Stroked(p1, 0x000000).Select(r => Box(p1, r)), b => b == (191.5, 191.5, 84.1, 775.0));
        Assert.Contains(Stroked(p2, 0x000000).Select(r => Box(p2, r)), b => b.Left == 191.5 && b.Right == 191.5 && b.Top == 52.1 && b.Bottom > 52.1);
        // BatchB (Left=4300, W=600 -> x=251..281 -> inset to 251.5..280.5): p1 y=84.6..774.5, p2 y=52.6..GF-0.5
        Assert.Contains(Stroked(p1, 0x000000).Select(r => Box(p1, r)), b => b == (251.5, 251.5, 84.6, 774.5));
        Assert.Contains(Stroked(p1, 0x000000).Select(r => Box(p1, r)), b => b == (280.5, 280.5, 84.6, 774.5));
        Assert.Contains(Stroked(p2, 0x000000).Select(r => Box(p2, r)), b => b.Left == 251.5 && b.Right == 251.5 && b.Top == 52.6);
        // BatchDiag (Left=5200, W=200 -> x=296..306, unshifted): p1 87.1..775.0, p2 52.1..GF
        Assert.Contains(Stroked(p1, 0x000000).Select(r => Box(p1, r)), b => b == (296.0, 306.0, 87.1, 775.0));
        Assert.Contains(Stroked(p2, 0x000000).Select(r => Box(p2, r)), b => b.Left == 296.0 && b.Right == 306.0 && b.Top == 52.1 && b.Bottom > 52.1);
    }

    [Fact]
    public async Task UltraThinBoxDoesNotVanishWhenStrokeWidthExceedsBoxWidth()
    {
        var report = Parse(ReportDocument.CreateBlank());
        var header = report.Sections.Single(s => s.Type == SectionType.ReportHeader);
        header.HeightTwips = 800;
        header.Objects.Add(new BoxObject
        {
            Name = "ThinBox",
            Bounds = new(200, 100, 20, 400), // 1pt wide, 2pt border -> xr <= xl
            Format = new ObjectFormat
            {
                BorderColor = "#0000FF",
                BorderWidthTwips = 40,
                BorderLeft = 1,
                BorderRight = 1,
                BorderTop = 1,
                BorderBottom = 1
            }
        });

        using var pdf = await Print(report);
        var page = Assert.Single(pdf.GetPages());
        var stroke = Assert.Single(Stroked(page, Blue));
        // Centered at x = 22.5, y inset 1pt (18..36).
        Assert.Equal((22.5, 22.5, 18.0, 36.0), Box(page, stroke));
    }

    private static (double Left, double Right, double Top, double Bottom) Box(Page page, PdfRectangle r) =>
        (Math.Round(r.Left, 2), Math.Round(r.Right, 2), Math.Round(page.Height - r.Top, 2), Math.Round(page.Height - r.Bottom, 2));

    private static PdfRectangle[] Stroked(Page page, int rgb) => page.Paths
        .Where(p => p.IsStroked && p.StrokeColor != null && ColorMatches(p.StrokeColor.ToRGBValues(), rgb))
        .Select(p => p.GetBoundingRectangle()!.Value).ToArray();

    private static PdfRectangle[] Filled(Page page, int rgb) => page.Paths
        .Where(p => p.IsFilled && p.FillColor != null && ColorMatches(p.FillColor.ToRGBValues(), rgb))
        .Select(p => p.GetBoundingRectangle()!.Value).ToArray();

    private static bool ColorMatches((double R, double G, double B) c, int rgb) =>
        Math.Abs(c.R * 255 - (rgb >> 16)) < 2 && Math.Abs(c.G * 255 - ((rgb >> 8) & 255)) < 2 && Math.Abs(c.B * 255 - (rgb & 255)) < 2;
}
