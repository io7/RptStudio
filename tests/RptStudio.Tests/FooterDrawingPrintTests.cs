using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Colors;
using Xunit;

namespace RptStudio.Tests;

// Lines and boxes from the report header, or from the group header, that end in the report
// footer or the page footer. The designs are GroupDrawings.rpt with its group drawings taken
// out and the drawings below added in code, printed with CustomerGroups.json: the layout of
// the SP40 cases named at each test, whose drawings sit at these places.
public sealed class FooterDrawingPrintTests
{
    private const int Red = 0xFF0000, Blue = 0x0000FF, Green = 0x00C000, Olive = 0x808000, Guide = 0xC000A0, Frame = 0x1870B8,
        Band = 0x5F3A1F;

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    [Fact]
    public async Task AReportHeaderLineAndBoxEndInTheReportFooter()
    {
        // SP40 case SapReportSpan (R-019, sap/SapReportSpan/sap.pdf): a red line and a blue box
        // in the report header from 40 to 180 twips, ended 180 twips into the report footer.
        // SAP draws both from 37.1 to 187.1, 9pt below the second group's footer.
        var report = Design(d => [d.Line(Red, d.ReportHeader, 4800, d.ReportFooter), d.Box(Blue, d.ReportHeader, 5400, 480, d.ReportFooter)]);
        using var pdf = await Print(report);
        var page = Assert.Single(pdf.GetPages());
        AssertLines(page, Red, 276, (37.1, 187.1));
        AssertBox(page, Blue, 306, 330, 37.1, 187.1);
        // SAP paints the box, then the page header's band over it, then the line over the band.
        var paths = page.Paths.ToList();
        int band = paths.FindIndex(p => p.IsFilled && Is(p.FillColor, Band));
        Assert.InRange(paths.FindLastIndex(p => p.IsStroked && Is(p.StrokeColor, Blue)), 0, band - 1);
        Assert.True(paths.FindIndex(p => p.IsStroked && Is(p.StrokeColor, Red)) > band, "The line paints under the band.");
        await AssertSameText(page, Design(_ => []));
    }

    [Fact]
    public async Task BoxesToAFooterThatSp40WasNotMeasuredForKeepTheirLocalSize()
    {
        // SP40 was measured for a box from the report header to the report footer only. A box
        // from the report header to the page footer, and one from the group header to the report
        // footer, keep their local height, in every group; the line beside them still extends.
        var report = Design(d => [d.Box(Blue, d.ReportHeader, 5400, 480, d.PageFooter), d.Box(Green, d.GroupHeader, 6000, 480, d.ReportFooter),
            d.Line(Red, d.ReportHeader, 4800, d.ReportFooter)]);
        using var pdf = await Print(report);
        var page = Assert.Single(pdf.GetPages());
        AssertLines(page, Red, 276, (37.1, 187.1));
        AssertBox(page, Blue, 306, 330, 37.1, 44.1);
        AssertBox(page, Green, 336, 360, 84.1, 91.1);
        AssertBox(page, Green, 336, 360, 126.1, 133.1);
    }

    [Fact]
    public async Task ReportAndGroupHeaderLinesEndInTheirFootersAndTheLaterGroupsPrintNone()
    {
        // SP40 case SapFooters (review of PR #141 at f71025b, native/SapFooters/sap.pdf, the same
        // PDF as S-Footers' input and resaved prints): lines from 40 to 180 twips, in the report
        // header to the report footer (red) and to the page footer (blue), and in the group
        // header to the report footer (green), each ended 180 twips into its footer. SAP draws
        // red to 187.1 and blue to 784, 9pt into the page footer at 775. It draws green once,
        // from the first group's header at 84.1 to 187.1, and nothing in the second group's.
        // A short line that ends in its own section keeps its place.
        var report = Design(d => [d.Line(Red, d.ReportHeader, 4800, d.ReportFooter), d.Line(Blue, d.ReportHeader, 5400, d.PageFooter),
            d.Line(Green, d.GroupHeader, 6000, d.ReportFooter), d.Line(Olive, d.ReportHeader, 8000, null)]);
        using var pdf = await Print(report);
        var page = Assert.Single(pdf.GetPages());
        AssertLines(page, Red, 276, (37.1, 187.1));
        AssertLines(page, Blue, 306, (37.1, 784));
        AssertLines(page, Green, 336, (84.1, 187.1));
        AssertLines(page, Olive, 436, (37.1, 44.1));
        await AssertSameText(page, Design(_ => []));
    }

    [Fact]
    public async Task OnlyTheGroupLineStartsInsideTheIndentedTable()
    {
        var report = Design(d => [d.Line(Red, d.ReportHeader, 4800, d.ReportFooter), d.Line(Green, d.GroupHeader, 6000, d.ReportFooter)]);
        foreach (var item in report.Sections.Where(s => s.Type != SectionType.ReportHeader).SelectMany(s => s.Objects))
            item.Bounds = item.Bounds with { Left = item.Bounds.Left + 600 };
        using var pdf = await Print(report);
        var page = Assert.Single(pdf.GetPages());
        AssertLines(page, Red, 276, (37.1, 187.1));
        AssertLines(page, Green, 366, (84.1, 187.1));
    }

    [Fact]
    public async Task AGroupHeaderLineToThePageFooterPrintsOnceFromTheFirstGroup()
    {
        // SP40 case S4-head-x20 (review of PR #141 at f71025b, print-regression/sp40/S4-head-x20):
        // GroupGuide ended 500 twips into the page footer, written by this build byte for byte
        // as SAP printed it, with CustomerGroups.json repeated to 20 rows. SAP draws the guide
        // once, from the first group's header at 84.1 to 800, and the frames of both groups.
        var doc = ReportDocument.Open(Fixture("GroupDrawings.rpt"));
        int pageFooter = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page footer");
        var guide = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupGuide");
        var saved = doc.SetDrawingDestination(new(guide.Id, pageFooter, 500));
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(saved, CustomerGroups(20))).Pdf);
        var page = Assert.Single(pdf.GetPages());
        AssertLines(page, Guide, 72, (84.1, 800));
        AssertBox(page, Frame, 90, 114, 84.1, 190.1);
        AssertBox(page, Frame, 90, 114, 198.1, 376.1);
        Assert.Equal(8, Paths(page, Frame).Length);
    }

    // A footer that does not print below the drawing on its page is no destination: the
    // drawing keeps its local height, 7pt, and no line runs down the page. Drawings to the
    // footer that does print still end in it. SP40 was not measured for these reports.
    [Theory]
    [InlineData("report footer suppressed", true, false)]
    [InlineData("report footer suppressed by a formula", true, false)]
    [InlineData("report footer suppressed when blank", true, false)]
    [InlineData("report footer too tall for the page", true, false)]
    [InlineData("page footer suppressed", false, true)]
    [InlineData("page footer hidden on page 1", false, true)]
    [InlineData("three pages", true, true)]
    [InlineData("no records", true, true)]
    [InlineData("record selection", true, true)]
    [InlineData("group selection", true, true)]
    public async Task AFooterThatDoesNotPrintBelowTheDrawingKeepsItLocal(string variant, bool reportFooterLocal, bool pageFooterLocal)
    {
        var report = Design(d => [d.Line(Red, d.ReportHeader, 4800, d.ReportFooter), d.Line(Blue, d.ReportHeader, 5400, d.PageFooter),
            d.Line(Green, d.GroupHeader, 6000, d.ReportFooter)]);
        Section Footer(SectionType type) => report.Sections.Single(s => s.Type == type);
        switch (variant)
        {
            case "record selection": report.RecordSelectionFormula = "False"; break;
            case "group selection": report.GroupSelectionFormula = "False"; break;
            case "report footer suppressed": Replace(report, Footer(SectionType.ReportFooter), s => Copy(s, suppress: true)); break;
            case "report footer suppressed by a formula":
                Replace(report, Footer(SectionType.ReportFooter), s => Copy(s, suppressFormula: "{customer.credit_limit} > 0")); break;
            case "report footer suppressed when blank": Replace(report, Footer(SectionType.ReportFooter), s => Copy(s, suppressBlank: true)); break;
            case "report footer too tall for the page": Footer(SectionType.ReportFooter).HeightTwips = 14000; break;
            case "page footer suppressed": Replace(report, Footer(SectionType.PageFooter), s => Copy(s, suppress: true)); break;
            case "page footer hidden on page 1": Replace(report, Footer(SectionType.PageFooter), s => Copy(s, suppressFormula: "PageNumber = 1")); break;
        }
        var rows = variant switch
        {
            "three pages" => CustomerGroups(122),
            "no records" => JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>() }),
            _ => CustomerGroups(3),
        };
        using var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(report, PrintData.Read(rows, report), new HashSet<string>())).Pdf);
        var first = pdf.GetPage(1);
        AssertLines(first, Red, 276, (37.1, reportFooterLocal ? 44.1 : 187.1));
        AssertLines(first, Blue, 306, (37.1, pageFooterLocal ? 44.1 : 784));
        var green = Paths(first, Green);
        if (reportFooterLocal) Assert.All(green, line => Assert.True(Near(line.Height, 7), $"Green line {line.Height}pt long."));
        else AssertLines(first, Green, 336, (84.1, 187.1));
        foreach (var page in pdf.GetPages().Skip(1))
            Assert.All(new[] { Red, Blue, Green }.SelectMany(rgb => Paths(page, rgb)), line => Assert.True(line.Height <= 7.1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task APageFooterLineKeepsItsLocalSizeOutsideTheMeasuredGrouping(int groups)
    {
        // These controls preserve the previous print for layouts without an SP40 reference.
        var report = Design(d => [d.Line(Blue, d.ReportHeader, 5400, d.PageFooter)]);
        if (groups == 0)
        {
            report.Groups.Clear();
            report.Sections.RemoveAll(s => s.Type is SectionType.GroupHeader or SectionType.GroupFooter);
        }
        else
        {
            report.Groups.Add(new GroupDefinition { Level = 1, TableName = "customer", FieldName = "credit_limit" });
            report.Sections.Insert(report.Sections.FindIndex(s => s.Type == SectionType.Details),
                new Section { Type = SectionType.GroupHeader, GroupLevel = 1, HeightTwips = 200 });
            report.Sections.Insert(report.Sections.FindIndex(s => s.Type == SectionType.GroupFooter),
                new Section { Type = SectionType.GroupFooter, GroupLevel = 1, HeightTwips = 200 });
        }
        var data = PrintData.Read(CustomerGroups(3), report);
        using var pdf = PdfDocument.Open((await ModelPrinter.RenderAsync(report, data, new HashSet<string>())).Pdf);
        Assert.Equal(1, pdf.NumberOfPages);
        AssertLines(pdf.GetPage(1), Blue, 306, (37.1, 44.1));
    }

    [Fact]
    public void AReportWithoutFooterDrawingsKeepsItsConvertedReport()
    {
        using var input = new MemoryStream(Fixture("BasicSyntax.rpt"));
        var report = RptParser.Parse(input).Report!;
        var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
        string converted = rdl;
        Assert.Null(GroupDrawingPrint.Mark(report, ref rdl, hasRows: true));
        Assert.Equal(converted, rdl);
    }

    // GroupDrawings.rpt without its group drawings, with the drawings the callback adds.
    private static ReportDefinition Design(Func<DesignSections, IEnumerable<ShapeObject>> add)
    {
        using var input = new MemoryStream(Fixture("GroupDrawings.rpt"));
        var report = RptParser.Parse(input).Report!;
        var header = report.Sections.Single(s => s.Type == SectionType.GroupHeader);
        var guide = header.Objects.OfType<LineObject>().Single(o => o.EndSection != null);
        var frame = header.Objects.OfType<BoxObject>().Single(o => o.EndSection != null);
        header.Objects.Remove(guide);
        header.Objects.Remove(frame);
        var sections = new DesignSections(report, guide.Format, frame.Format);
        foreach (var shape in add(sections).ToArray())
            sections.Placed[shape].Objects.Add(shape);
        return report;
    }

    private sealed class DesignSections(ReportDefinition report, ObjectFormat lineFormat, ObjectFormat boxFormat)
    {
        internal Dictionary<ShapeObject, Section> Placed { get; } = [];
        internal Section ReportHeader => Single(SectionType.ReportHeader);
        internal Section GroupHeader => Single(SectionType.GroupHeader);
        internal Section ReportFooter => Single(SectionType.ReportFooter);
        internal Section PageFooter => Single(SectionType.PageFooter);
        private Section Single(SectionType type) => report.Sections.Single(s => s.Type == type);

        // From 40 to 180 twips in its section, ended 180 twips into the footer.
        internal ShapeObject Line(int rgb, Section section, int left, Section? end) =>
            Place(new LineObject { Name = $"Line{rgb:X6}", Bounds = new(left, 40, 0, 140), Format = lineFormat with { BorderColor = $"#{rgb:X6}" },
                EndSection = end, EndBottomTwips = end == null ? 0 : 180 }, section);

        internal ShapeObject Box(int rgb, Section section, int left, int width, Section? end) =>
            Place(new BoxObject { Name = $"Box{rgb:X6}", Bounds = new(left, 40, width, 140), Format = boxFormat with { BorderColor = $"#{rgb:X6}" },
                EndSection = end, EndBottomTwips = end == null ? 0 : 180 }, section);

        private ShapeObject Place(ShapeObject shape, Section section)
        {
            Placed.Add(shape, section);
            return shape;
        }
    }

    // A section's format is fixed once read; swap in a copy and point the drawings that end
    // in it at the copy.
    private static void Replace(ReportDefinition report, Section section, Func<Section, Section> copy)
    {
        var replacement = copy(section);
        report.Sections[report.Sections.IndexOf(section)] = replacement;
        foreach (var shape in report.Sections.SelectMany(s => s.Objects).OfType<ShapeObject>().Where(s => s.EndSection == section))
            shape.EndSection = replacement;
    }

    private static Section Copy(Section s, bool? suppress = null, string? suppressFormula = null, bool? suppressBlank = null) => new()
    {
        Type = s.Type, GroupLevel = s.GroupLevel, HeightTwips = s.HeightTwips, Suppress = suppress ?? s.Suppress,
        NewPageBefore = s.NewPageBefore, NewPageAfter = s.NewPageAfter, ResetPageNumber = s.ResetPageNumber,
        PrintAtBottomOfPage = s.PrintAtBottomOfPage, Underlay = s.Underlay, KeepTogether = s.KeepTogether,
        SuppressBlank = suppressBlank ?? s.SuppressBlank, RepeatGroupHeader = s.RepeatGroupHeader,
        SuppressFormula = suppressFormula ?? s.SuppressFormula, NewPageBeforeFormula = s.NewPageBeforeFormula,
        NewPageAfterFormula = s.NewPageAfterFormula, NewPageAfterRecords = s.NewPageAfterRecords,
        NewPageAfterRecordsFormula = s.NewPageAfterRecordsFormula, BackColorFormula = s.BackColorFormula,
        BackColor = s.BackColor, Objects = s.Objects,
    };

    private static async Task<PdfDocument> Print(ReportDefinition report) =>
        PdfDocument.Open((await ModelPrinter.RenderAsync(report, PrintData.Read(CustomerGroups(3), report), new HashSet<string>())).Pdf);

    // Every letter prints where it printed without the drawings.
    private static async Task AssertSameText(Page page, ReportDefinition plain)
    {
        using var baseline = await Print(plain);
        Assert.Equal(1, baseline.NumberOfPages);
        Assert.Equal(baseline.GetPage(1).Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)),
            page.Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)));
    }

    // CustomerGroups.json's rows repeated to the given count.
    private static JsonElement CustomerGroups(int count)
    {
        using var source = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        var rows = source.RootElement.GetProperty("rows").EnumerateArray().Select(r => r.Clone()).ToArray();
        return JsonSerializer.SerializeToElement(new { rows = Enumerable.Range(0, count).Select(i => rows[i % rows.Length]).ToArray() });
    }

    // The upright 1pt lines of one colour on a page, top to bottom, are stroked 0.5pt right of x.
    private static void AssertLines(Page page, int rgb, double x, params (double Top, double Bottom)[] pieces)
    {
        double strokeX = x + 0.5;
        var lines = Paths(page, rgb).OrderByDescending(p => p.Top).ToArray();
        Assert.Equal(pieces.Length, lines.Length);
        foreach (var (line, piece) in lines.Zip(pieces))
            Assert.True(Near(line.Left, strokeX) && Near(line.Right, strokeX) && Near(page.Height - line.Top, piece.Top)
                && Near(page.Height - line.Bottom, piece.Bottom),
                $"Page {page.Number}: #{rgb:X6} line at x {line.Left}, {page.Height - line.Top}-{page.Height - line.Bottom} instead of x {strokeX}, {piece}.");
    }

    private static void AssertBox(Page page, int rgb, double left, double right, double top, double bottom)
    {
        const double inset = 0.5;
        double sl = left + inset, sr = right - inset, st = top + inset, sb = bottom - inset;
        var edges = Paths(page, rgb);
        foreach (double x in new[] { sl, sr })
            Assert.Contains(edges, p => Near(p.Left, x) && Near(p.Right, x)
                && Near(page.Height - p.Top, st) && Near(page.Height - p.Bottom, sb));
        foreach (double y in new[] { st, sb })
            Assert.Contains(edges, p => Near(p.Left, sl) && Near(p.Right, sr)
                && Near(page.Height - p.Top, y) && Near(page.Height - p.Bottom, y));
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) <= .1;

    private static PdfRectangle[] Paths(Page page, int rgb) => page.Paths
        .Where(p => p.IsStroked && p.StrokeColor != null && ColorMatches(p.StrokeColor.ToRGBValues(), rgb))
        .Select(p => p.GetBoundingRectangle()!.Value).ToArray();

    private static bool Is(IColor? color, int rgb) => color != null && ColorMatches(color.ToRGBValues(), rgb);

    private static bool ColorMatches((double R, double G, double B) c, int rgb) =>
        Math.Abs(c.R * 255 - (rgb >> 16)) < 1 && Math.Abs(c.G * 255 - ((rgb >> 8) & 255)) < 1
        && Math.Abs(c.B * 255 - (rgb & 255)) < 1;
}
