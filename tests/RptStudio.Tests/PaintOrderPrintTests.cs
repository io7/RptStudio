using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Graphics.Colors;
using Xunit;

namespace RptStudio.Tests;

public sealed class PaintOrderPrintTests
{
    private const int SectionGrey = 0xE0E0E0;
    private const int Guide = 0xC000A0;
    private const int Frame = 0x1870B8;
    private const int HeaderBand = 0x5F3A1F;
    private const int FieldYellow = 0xFFFF00;
    private const int RedLine = 0xFF0000;
    private const int BlueBox = 0x0000FF;

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static ReportDefinition Parse(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return RptParser.Parse(stream).Report!;
    }

    private static void SetSectionBackColor(ReportDefinition report, Section section, string backColor, int? heightTwips = null)
    {
        var replacement = new Section
        {
            Type = section.Type, GroupLevel = section.GroupLevel, HeightTwips = heightTwips ?? section.HeightTwips,
            Suppress = section.Suppress, NewPageBefore = section.NewPageBefore, NewPageAfter = section.NewPageAfter,
            ResetPageNumber = section.ResetPageNumber, PrintAtBottomOfPage = section.PrintAtBottomOfPage,
            Underlay = section.Underlay, KeepTogether = section.KeepTogether, SuppressBlank = section.SuppressBlank,
            RepeatGroupHeader = section.RepeatGroupHeader, SuppressFormula = section.SuppressFormula,
            NewPageBeforeFormula = section.NewPageBeforeFormula, NewPageAfterFormula = section.NewPageAfterFormula,
            NewPageAfterRecords = section.NewPageAfterRecords, NewPageAfterRecordsFormula = section.NewPageAfterRecordsFormula,
            BackColorFormula = section.BackColorFormula, BackColor = backColor, Objects = section.Objects
        };
        report.Sections[report.Sections.IndexOf(section)] = replacement;
        foreach (var shape in report.Sections.SelectMany(s => s.Objects).OfType<ShapeObject>().Where(s => s.EndSection == section))
            shape.EndSection = replacement;
    }

    [Fact]
    public async Task DetailsSectionFillPaintsBehindGroupBoxesAndLinesAcrossEveryPage()
    {
        // SP40 case DetailsBack (evidence/review-136-05cd460/verify-L3/sap/DetailsBack/sap.pdf):
        // Details BackColor #E0E0E0 paints first (Layer 1), then PageHeader/group boxes (Layer 2),
        // then group lines (Layer 3), then text (Layer 4), on both split pages (p1, p2) and same-page groups (p3).
        var report = Parse(Fixture("GroupDrawings.rpt"));
        SetSectionBackColor(report, report.Sections.Single(s => s.Type == SectionType.Details), "#E0E0E0");

        using var input = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var rows = Enumerable.Repeat(input.RootElement.GetProperty("rows")[0], 115)
            .Concat(Enumerable.Repeat(input.RootElement.GetProperty("rows")[1], 10))
            .ToArray();
        var data = JsonSerializer.SerializeToElement(new { rows });
        var result = await ModelPrinter.RenderAsync(report, PrintData.Read(data, report), new HashSet<string>());
        Assert.Empty(result.Warnings);

        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(3, pdf.NumberOfPages);
        for (int p = 1; p <= 3; p++)
        {
            var page = pdf.GetPage(p);
            var paths = page.Paths.ToList();
            int lastGrey = paths.FindLastIndex(x => x.IsFilled && Is(x.FillColor, SectionGrey));
            int firstBox = paths.FindIndex(x => (x.IsFilled && Is(x.FillColor, HeaderBand)) || (x.IsStroked && Is(x.StrokeColor, Frame)));
            int lastBox = paths.FindLastIndex(x => x.IsStroked && Is(x.StrokeColor, Frame));
            int firstLine = paths.FindIndex(x => x.IsStroked && Is(x.StrokeColor, Guide));
            Assert.True(lastGrey >= 0, $"Page {p} missing Details #E0E0E0 fill.");
            Assert.True(firstBox > lastGrey, $"Page {p} painted Details fill over boxes ({lastGrey} >= {firstBox}).");
            Assert.True(firstLine > lastBox, $"Page {p} painted line before boxes ({firstLine} <= {lastBox}).");

            // Raster check: magenta guide and blue frame stay visible over the grey Details band.
            var rendered = PrintedReport.ReadPage(result.Pdf, p);
            using var bitmap = SKBitmap.Decode(rendered.Image);
            Assert.True(bitmap.Pixels.Any(px => px.Red > 150 && px.Green < 40 && px.Blue > 120),
                $"Page {p} magenta guide hidden by Details fill.");
            Assert.True(bitmap.Pixels.Any(px => px.Red < 50 && px.Green > 80 && px.Green < 140 && px.Blue > 150),
                $"Page {p} blue frame hidden by Details fill.");
        }
    }

    [Fact]
    public async Task SamePageReportPaintsSectionFillThenBoxThenLineThenFieldFill()
    {
        // Even with no spanning drawings, variables or conditional formats (where CanRenderDirectly
        // would otherwise bypass pagination), SP40 paints: section fill -> box -> line -> object fill & text.
        var report = Parse(ReportDocument.CreateBlank());
        var header = report.Sections.Single(s => s.Type == SectionType.ReportHeader);
        SetSectionBackColor(report, header, "#E0E0E0", heightTwips: 1200);
        header = report.Sections.Single(s => s.Type == SectionType.ReportHeader);
        header.Objects.Add(new TextObject
        {
            Name = "ShadedLabel",
            Text = "Over",
            Bounds = new(600, 120, 1600, 300),
            Format = new ObjectFormat { BackColor = "#FFFF00", FontName = "Arial", FontSize = 10 }
        });
        header.Objects.Add(new LineObject
        {
            Name = "Rule",
            Bounds = new(400, 200, 2000, 0),
            Format = new ObjectFormat { BorderColor = "#FF0000", BorderWidthTwips = 20, BorderTop = 1 }
        });
        header.Objects.Add(new BoxObject
        {
            Name = "Panel",
            Bounds = new(500, 100, 1800, 500),
            Format = new ObjectFormat { BorderColor = "#0000FF", BorderWidthTwips = 20, BorderLeft = 1, BorderRight = 1, BorderTop = 1, BorderBottom = 1 }
        });

        var data = JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>() });
        var result = await ModelPrinter.RenderAsync(report, PrintData.Read(data, report), new HashSet<string>());
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var paths = page.Paths.ToList();
        int sectionFill = paths.FindIndex(x => x.IsFilled && Is(x.FillColor, SectionGrey));
        int box = paths.FindLastIndex(x => x.IsStroked && Is(x.StrokeColor, BlueBox));
        int line = paths.FindIndex(x => x.IsStroked && Is(x.StrokeColor, RedLine));
        int fieldFill = paths.FindIndex(x => x.IsFilled && Is(x.FillColor, FieldYellow));
        Assert.True(sectionFill >= 0 && box > sectionFill && line > box && fieldFill > line,
            $"Expected sectionFill({sectionFill}) < box({box}) < line({line}) < fieldFill({fieldFill}).");
    }

    [Fact]
    public async Task AuthoredBoxNamedLikeGeneratedInfrastructureStillPaintsInLayer2WithHalfWidthInset()
    {
        var report = Parse(ReportDocument.CreateBlank());
        var header = report.Sections.Single(s => s.Type == SectionType.ReportHeader);
        SetSectionBackColor(report, header, "#E0E0E0", heightTwips: 1000);
        header = report.Sections.Single(s => s.Type == SectionType.ReportHeader);
        header.Objects.Add(new LineObject
        {
            Name = "Rule",
            Bounds = new(400, 200, 2000, 0),
            Format = new ObjectFormat { BorderColor = "#FF0000", BorderWidthTwips = 20, BorderTop = 1 }
        });
        header.Objects.Add(new BoxObject
        {
            Name = "Band_Panel",
            Bounds = new(500, 100, 1800, 500),
            Format = new ObjectFormat { BorderColor = "#0000FF", BackColor = "#FFFF00", BorderWidthTwips = 20, BorderLeft = 1, BorderRight = 1, BorderTop = 1, BorderBottom = 1 }
        });

        var data = JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>() });
        var result = await ModelPrinter.RenderAsync(report, PrintData.Read(data, report), new HashSet<string>());
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var paths = page.Paths.ToList();
        int sectionFill = paths.FindIndex(x => x.IsFilled && Is(x.FillColor, SectionGrey));
        int box = paths.FindLastIndex(x => x.IsStroked && Is(x.StrokeColor, BlueBox));
        int line = paths.FindIndex(x => x.IsStroked && Is(x.StrokeColor, RedLine));
        Assert.True(sectionFill >= 0 && box > sectionFill && line > box,
            $"Expected Band_Panel box({box}) between sectionFill({sectionFill}) and line({line}).");
        // Verify Band_Panel also got the 0.5pt inset (left = 12 + 25 + 0.5 = 37.5).
        var blueEdges = paths.Where(x => x.IsStroked && Is(x.StrokeColor, BlueBox))
            .Select(x => x.GetBoundingRectangle()!.Value).ToArray();
        Assert.Contains(blueEdges, r => Math.Abs(r.Left - 37.5) < 0.1 && Math.Abs(r.Right - 37.5) < 0.1);
    }

    [Fact]
    public async Task ObjectOwnBackColorMatchingSectionColorStaysInTextLayerOverDrawings()
    {
        var report = Parse(Fixture("GroupDrawings.rpt"));
        var details = report.Sections.Single(s => s.Type == SectionType.Details);
        SetSectionBackColor(report, details, "#E0E0E0");
        details = report.Sections.Single(s => s.Type == SectionType.Details);
        var nameField = details.Objects.OfType<FieldObject>().First();
        nameField.Format = nameField.Format with { BackColor = "#E0E0E0" };

        using var input = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var data = JsonSerializer.SerializeToElement(new { rows = input.RootElement.GetProperty("rows") });
        var result = await ModelPrinter.RenderAsync(report, PrintData.Read(data, report), new HashSet<string>());
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var paths = page.Paths.ToList();
        int firstLine = paths.FindIndex(x => x.IsStroked && Is(x.StrokeColor, Guide));
        int lastGrey = paths.FindLastIndex(x => x.IsFilled && Is(x.FillColor, SectionGrey));
        int firstGrey = paths.FindIndex(x => x.IsFilled && Is(x.FillColor, SectionGrey));
        // Neighboring inherited cells still move to Layer 1 (< firstLine), while the explicitly coloured field stays in Layer 4 (> firstLine).
        Assert.True(firstGrey >= 0 && firstGrey < firstLine, $"Inherited section fills should paint before line ({firstGrey} vs {firstLine}).");
        Assert.True(lastGrey > firstLine, $"Explicit object BackColor matching section color should stay after line ({lastGrey} vs {firstLine}).");
    }

    private static bool Is(IColor? color, int rgb) => color != null && color.ToRGBValues() is var (r, g, b) &&
        Math.Abs(r * 255 - (rgb >> 16)) < 2 && Math.Abs(g * 255 - ((rgb >> 8) & 255)) < 2 && Math.Abs(b * 255 - (rgb & 255)) < 2;
}
