using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using Xunit;

namespace RptStudio.Tests;

// Drawings that cross nonrepeating group header sections or group levels.
public sealed class SplitGroupHeaderDrawingPrintTests
{
    private const int Red = 0xFF0000, Blue = 0x0000FF, Green = 0x00C000, Orange = 0xFF8000, Purple = 0x8000FF, Brown = 0x804000, Teal = 0x008080;
    // Points: the body top, and the heights of the first header section, a detail row and the footer.
    private const double BodyTop = 82.1, Header1 = 15, Row = 12, Footer = 15;

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    [Fact]
    public async Task DrawingsBetweenNestedGroupsUseTheFirstInnerHeaderAndFooter()
    {
        // SP40, SapNested: one account in the first tier, two in the second. The second
        // account has its own red guide but no new blue guide or orange frame.
        var report = NestedDesign();
        var data = Rows(("Key", 1), ("Strategic", 2));
        using var pdf = await Print(report, data);
        var page = Assert.Single(pdf.GetPages());
        Assert.Equal([(99.1, 130.6), (166.1, 197.6), (203.1, 234.6)], Ink(page, Red, 276));
        Assert.Equal([(84.1, 130.6), (151.1, 197.6)], Ink(page, Green, 306));
        Assert.Equal([(99.1, 143.1), (166.1, 247.1)], Ink(page, Blue, 336));
        AssertBox(page, Orange, 366, 390, (99.1, 143.1), (166.1, 247.1));
        foreach (var header in report.Sections.Where(s => s.Type == SectionType.GroupHeader))
            header.Objects.RemoveAll(o => o is ShapeObject);
        await AssertSameText(page, report, data);
    }

    [Fact]
    public async Task CrossLevelEndFollowsTheStoredOffsetAndThePrintedRows()
    {
        var report = NestedDesign();
        foreach (var shape in report.Sections.SelectMany(s => s.Objects).OfType<ShapeObject>().Where(s => s.EndSection != null))
            shape.EndBottomTwips = 100;
        // Three inner groups of 37 points each. The first inner footer starts at 121.6
        // and the outer footer starts at 208.1. Each endpoint lies five points below it.
        using var pdf = await Print(report, Rows(("Key", 3)));
        var page = Assert.Single(pdf.GetPages());
        Assert.Equal([(84.1, 126.6)], Ink(page, Green, 306));
        Assert.Equal([(99.1, 213.1)], Ink(page, Blue, 336));
        AssertBox(page, Orange, 366, 390, (99.1, 213.1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrossLevelDrawingsStayLocalWithASelectionOrAcrossPages(bool split)
    {
        var report = NestedDesign();
        if (!split) report.RecordSelectionFormula = "True";
        int count = split ? 24 : 2;
        using var pdf = await Print(report, Rows(("Key", count)));
        Assert.Equal(split ? 2 : 1, pdf.NumberOfPages);
        Assert.Equal([(84.1, 91.1)], Ink(pdf.GetPage(1), Green, 306));
        var blue = pdf.GetPages().SelectMany(p => Paths(p, Blue)).ToArray();
        Assert.Equal(count, blue.Length);
        Assert.All(blue, p => Assert.True(Near(p.Height, 7)));
        var orange = pdf.GetPages().SelectMany(p => Paths(p, Orange)).ToArray();
        Assert.Equal(count * 4, orange.Length);
        Assert.All(orange, p => Assert.True(Near(p.Height, 6) || Near(p.Height, 0)));
    }

    private static ReportDefinition NestedDesign()
    {
        using var input = new MemoryStream(Fixture("GroupDrawings.rpt"));
        var report = RptParser.Parse(input).Report!;
        var outer = report.Sections.Single(s => s.Type == SectionType.GroupHeader);
        var footer = report.Sections.Single(s => s.Type == SectionType.GroupFooter);
        var guide = outer.Objects.OfType<LineObject>().Single(o => o.EndSection != null);
        var frame = outer.Objects.OfType<BoxObject>().Single(o => o.EndSection != null);
        outer.Objects.Remove(guide);
        outer.Objects.Remove(frame);
        report.Groups.Add(new GroupDefinition { Level = 1, TableName = "customer", FieldName = "account_code" });
        var inner = new Section { Type = SectionType.GroupHeader, GroupLevel = 1, HeightTwips = 250 };
        var innerFooter = new Section { Type = SectionType.GroupFooter, GroupLevel = 1, HeightTwips = 250 };
        report.Sections.Insert(report.Sections.IndexOf(outer) + 1, inner);
        report.Sections.Insert(report.Sections.IndexOf(footer), innerFooter);
        LineObject Line(int rgb, int left, Section end) => new()
        {
            Name = $"Line{rgb:X6}", Bounds = new(left, 40, 0, 140), Format = guide.Format with { BorderColor = $"#{rgb:X6}" },
            EndSection = end, EndBottomTwips = 180,
        };
        outer.Objects.Add(Line(Green, 5400, innerFooter));
        inner.Objects.Add(Line(Red, 4800, innerFooter));
        inner.Objects.Add(Line(Blue, 6000, footer));
        inner.Objects.Add(new BoxObject
        {
            Name = "OuterFrame", Bounds = new(6600, 40, 480, 140), Format = frame.Format with { BorderColor = "#FF8000" },
            EndSection = footer, EndBottomTwips = 180,
        });
        return report;
    }

    [Fact]
    public async Task DrawingsFromTheSecondHeaderSectionEndInTheirDetailAndFooterAsSp40PrintsThem()
    {
        // SP40 case S-Multi (review of PR #141 at f71025b, S-Multi/sap-input.pdf; its resaved print
        // and Sap-multi/sap.pdf are the same bytes): CustomerGroups.json, Key with one row, then
        // Strategic with two. The box ends 180 twips into each group's footer, the green line
        // 200 twips into the first detail row. The red line runs from the first header section
        // into the second, and the orange one stays in the second.
        var design = Design(header2Twips: 200, sp40: true);
        using var rows = JsonDocument.Parse(Fixture("CustomerGroups.json"));
        using var pdf = await Print(design.Report, rows.RootElement);
        var page = Assert.Single(pdf.GetPages());

        AssertBox(page, Blue, 306, 330, (98.1, 128.1), (150.1, 192.1));
        Assert.Equal([(98.1, 117.1), (150.1, 169.1)], Ink(page, Green, 336));
        Assert.Equal([(84.1, 105.1), (136.1, 157.1)], Ink(page, Red, 276));
        var orange = Paths(page, Orange);
        Assert.Equal(2, orange.Length);
        foreach (var (line, y) in orange.OrderByDescending(p => p.Top).Zip(new[] { 102.6, 154.6 }))
            Assert.True(Near(line.Left, 341) && Near(line.Right, 391) && Near(page.Height - line.Top, y) && Near(page.Height - line.Bottom, y));
        await AssertSameText(page, Design(header2Twips: 200, sp40: false).Report, rows.RootElement);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(500)]
    public async Task EndsFollowEachGroupsRowsAndSectionHeightsWhileShortStrokesStayShort(int header2Twips)
    {
        // Invented rows: groups of three, one and two rows. The rule is the one SP40 shows above:
        // the stored offset into the end section, wherever that section prints.
        var design = Design(header2Twips, sp40: true, controls: true);
        var data = Rows(("Basic", 3), ("Key", 1), ("Strategic", 2));
        using var pdf = await Print(design.Report, data);
        var page = Assert.Single(pdf.GetPages());

        double header2 = header2Twips / 20.0, top = BodyTop;
        var box = new List<(double, double)>();
        var green = new List<(double, double)>();
        var local = new List<(double, double)>();
        var first = new List<(double, double)>();
        foreach (int count in new[] { 3, 1, 2 })
        {
            double second = top + Header1, detail = second + header2, footer = detail + count * Row;
            box.Add((second + 1, footer + 9));
            green.Add((second + 1, detail + 10));
            local.Add((second + 1, second + 6));
            first.Add((top + 2, top + 9));
            top = footer + Footer;
        }
        AssertBox(page, Blue, 306, 330, [.. box]);
        Assert.Equal(green, Ink(page, Green, 336));
        // Negative controls: a stroke that ends in its own section, one from the first header
        // section to the footer, and one that extends to the bottom of its section.
        Assert.Equal(local, Ink(page, Purple, 406));
        Assert.Equal(first, Ink(page, Brown, 416));
        var teal = Ink(page, Teal, 426);
        Assert.Equal(3, teal.Count);
        Assert.All(teal.Zip(box), p => Assert.True(p.First.Bottom < p.Second.Item2 - 9));
        await AssertSameText(page, Design(header2Twips, sp40: false).Report, data);
    }

    [Theory]
    [InlineData("record selection")]
    [InlineData("group selection")]
    [InlineData("suppressed detail")]
    [InlineData("three header sections")]
    public async Task UnmeasuredLayoutsKeepTheLocalDrawingsOfMain(string variant)
    {
        // Selections that pass every row and group, a suppressed detail and a third header
        // section: SP40 has not printed these, so the drawings keep their local size.
        var data = Rows(("Basic", 3), ("Key", 1), ("Strategic", 2));
        using var pdf = await Print(Design(200, sp40: true, variant: variant).Report, data);
        var page = Assert.Single(pdf.GetPages());

        double third = variant == "three header sections" ? 8 : 0, row = variant == "suppressed detail" ? 0 : Row, top = BodyTop;
        var box = new List<(double, double)>();
        var green = new List<(double, double)>();
        foreach (int count in new[] { 3, 1, 2 })
        {
            double second = top + Header1;
            box.Add((second + 1, second + 9));
            green.Add((second + 1, second + 10));
            top = second + 10 + third + count * row + Footer;
        }
        AssertBox(page, Blue, 306, 330, [.. box]);
        Assert.Equal(green, Ink(page, Green, 336));
        await AssertSameText(page, Design(200, sp40: false, variant: variant).Report, data);
    }

    [Fact]
    public async Task AGroupOverAPageBreakKeepsItsLocalDrawings()
    {
        // SP40 has not printed a header of two sections over a page break.
        var design = Design(header2Twips: 200, sp40: true);
        using var pdf = await Print(design.Report, Rows(("Key", 70)));
        Assert.Equal(2, pdf.NumberOfPages);
        AssertBox(pdf.GetPage(1), Blue, 306, 330, (98.1, 106.1));
        Assert.Equal([(98.1, 107.1)], Ink(pdf.GetPage(1), Green, 336));
        Assert.Empty(Paths(pdf.GetPage(2), Blue));
        Assert.Empty(Paths(pdf.GetPage(2), Green));
    }

    private sealed record DesignedReport(ReportDefinition Report);

    // GroupDrawings.rpt without its two group drawings, a second header section and the
    // drawings of S-Multi at their stored places.
    private static DesignedReport Design(int header2Twips, bool sp40, bool controls = false, string? variant = null)
    {
        using var input = new MemoryStream(Fixture("GroupDrawings.rpt"));
        var report = RptParser.Parse(input).Report!;
        var header = report.Sections.Single(s => s.Type == SectionType.GroupHeader);
        var guide = header.Objects.OfType<LineObject>().Single(o => o.EndSection != null);
        var frame = header.Objects.OfType<BoxObject>().Single(o => o.EndSection != null);
        header.Objects.Remove(guide);
        header.Objects.Remove(frame);
        var second = new Section { Type = SectionType.GroupHeader, GroupLevel = header.GroupLevel, HeightTwips = header2Twips };
        report.Sections.Insert(report.Sections.IndexOf(header) + 1, second);
        switch (variant)
        {
            case "record selection": report.RecordSelectionFormula = "True"; break;
            case "group selection": report.GroupSelectionFormula = "True"; break;
            case "suppressed detail":
                int d = report.Sections.FindIndex(s => s.Type == SectionType.Details);
                var shown = report.Sections[d];
                report.Sections[d] = new Section { Type = shown.Type, GroupLevel = shown.GroupLevel, HeightTwips = shown.HeightTwips,
                    Objects = shown.Objects, Suppress = true };
                break;
            case "three header sections":
                report.Sections.Insert(report.Sections.IndexOf(second) + 1,
                    new Section { Type = SectionType.GroupHeader, GroupLevel = header.GroupLevel, HeightTwips = 160 });
                break;
        }
        if (!sp40) return new(report);

        var detail = report.Sections.Single(s => s.Type == SectionType.Details);
        var footer = report.Sections.Single(s => s.Type == SectionType.GroupFooter);
        LineObject Line(int rgb, int left, int top, int width, int height, Section end, int endBottom) => new()
        {
            Name = $"Line{rgb:X6}", Bounds = new(left, top, width, height), Format = guide.Format with { BorderColor = $"#{rgb:X6}" },
            EndSection = end, EndBottomTwips = endBottom,
        };
        header.Objects.Add(Line(Red, 4800, 40, 0, 120, second, 160));
        second.Objects.Add(new BoxObject
        {
            Name = "BoxGroupFooter", Bounds = new(5400, 20, 480, 160), Format = frame.Format with { BorderColor = "#0000FF" },
            EndSection = footer, EndBottomTwips = 180,
        });
        second.Objects.Add(Line(Green, 6000, 20, 0, 180, detail, 200));
        second.Objects.Add(Line(Orange, 6100, 100, 1000, 0, second, 100));
        if (controls)
        {
            second.Objects.Add(Line(Purple, 7400, 20, 0, 100, second, 120));
            header.Objects.Add(Line(Brown, 7600, 40, 0, 140, footer, 180));
            var extended = Line(Teal, 7800, 20, 0, 100, footer, 180);
            extended.ExtendToBottomOfSection = true;
            second.Objects.Add(extended);
        }
        return new(report);
    }

    private static JsonElement Rows(params (string Tier, int Count)[] groups) => JsonSerializer.SerializeToElement(new Dictionary<string, object>
    {
        ["rows"] = groups.SelectMany(g => Enumerable.Range(0, g.Count).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = $"{g.Tier}{i:00}", ["customer.account_code"] = $"{g.Tier[0]}{i:00}",
            ["customer.tier"] = g.Tier, ["customer.credit_limit"] = 10 + i,
        })).ToArray(),
    });

    private static async Task<PdfDocument> Print(ReportDefinition report, JsonElement rows) =>
        PdfDocument.Open((await ModelPrinter.RenderAsync(report, PrintData.Read(rows, report), new HashSet<string>())).Pdf);

    // Every letter prints where it printed without the drawings.
    private static async Task AssertSameText(Page page, ReportDefinition plain, JsonElement rows)
    {
        using var baseline = await Print(plain, rows);
        Assert.Equal(baseline.GetPage(1).Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)),
            page.Letters.Select(l => (l.Value, l.StartBaseLine, l.EndBaseLine)));
    }

    // A 1pt box printed as four strokes inset 0.5pt inside its bounds.
    private static void AssertBox(Page page, int rgb, double left, double right, params (double Top, double Bottom)[] pieces)
    {
        const double inset = 0.5;
        double sl = left + inset, sr = right - inset;
        var edges = Paths(page, rgb);
        Assert.Equal(4 * pieces.Length, edges.Length);
        foreach (var (top, bottom) in pieces)
        {
            double st = top + inset, sb = bottom - inset;
            foreach (double x in new[] { sl, sr })
                Assert.Contains(edges, p => Near(p.Left, x) && Near(p.Right, x) && Near(page.Height - p.Top, st) && Near(page.Height - p.Bottom, sb));
            foreach (double y in new[] { st, sb })
                Assert.Contains(edges, p => Near(p.Left, sl) && Near(p.Right, sr) && Near(page.Height - p.Top, y) && Near(page.Height - p.Bottom, y));
        }
    }

    // The ink of the upright 1pt strokes of one colour at x (stroked at x + 0.5), top to bottom, with touching strokes joined.
    private static List<(double Top, double Bottom)> Ink(Page page, int rgb, double x)
    {
        double strokeX = x + 0.5;
        var joined = new List<(double Top, double Bottom)>();
        foreach (var p in Paths(page, rgb).Where(p => Near(p.Left, strokeX) && Near(p.Right, strokeX))
            .Select(p => (Top: Math.Round(page.Height - p.Top, 1), Bottom: Math.Round(page.Height - p.Bottom, 1))).OrderBy(p => p.Top))
        {
            if (joined.Count > 0 && p.Top <= joined[^1].Bottom + .1) joined[^1] = (joined[^1].Top, Math.Max(joined[^1].Bottom, p.Bottom));
            else joined.Add(p);
        }
        return joined;
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) <= .1;

    private static PdfRectangle[] Paths(Page page, int rgb) => page.Paths
        .Where(p => p.IsStroked && p.StrokeColor != null && ColorMatches(p.StrokeColor.ToRGBValues(), rgb))
        .Select(p => p.GetBoundingRectangle()!.Value).ToArray();

    private static bool ColorMatches((double R, double G, double B) c, int rgb) =>
        Math.Abs(c.R * 255 - (rgb >> 16)) < 1 && Math.Abs(c.G * 255 - ((rgb >> 8) & 255)) < 1
        && Math.Abs(c.B * 255 - (rgb & 255)) < 1;
}
