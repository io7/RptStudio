using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class SubreportFrameTests
{
    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    // Both archived five-page prints leave two points for a single black border
    // under the page header when the kept child breaks before its own footer.
    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(false, 17, true)]
    [InlineData(false, 17, false)]
    public async Task KeptChildWithAFooterBreakReservesTopRoomOnBothSheets(bool hideHeader, double header, bool black)
    {
        var design = ReportDocument.Open(Read("SharedInvoices.rpt"));
        int pageHeader = design.Layout.Sections.ToList().FindIndex(s => s.Name == "Page header");
        while (design.Layout.Sections[pageHeader].Objects.LastOrDefault() is { } item)
            design = ReportDocument.Open(design.DeleteControl(item.Id));
        if (hideHeader)
            design = ReportDocument.Open(design.SetObjectFormat(new(new("", Section: pageHeader), [new("SectionSuppress", "true")])));
        if (!black)
        {
            // Keep the writer's placement for unmeasured border styles.
            var child = design.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Subreport");
            design = ReportDocument.Open(design.SetObjectFormat(new(new("", child.FormatIndex!.Value),
                [new("BorderColor", "#C04000")])));
        }
        foreach (var (section, name) in new[] { (0, "ChildStart"), (3, "ChildEnd") })
            design = ReportDocument.Open(design.InsertControl(new("/1", section, "Text", name, new(0, 0, 2000, 220), name)));
        var bytes = design.SetObjectFormat(new(new("/1", Section: 3),
            [new("NewPageBefore", Formula: "True", Syntax: "Crystal")]));
        using var input = JsonDocument.Parse(Read("SharedInvoices.json"));
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var doc = PdfDocument.Open(printed.Pdf);
        Assert.Equal(5, doc.NumberOfPages);
        foreach (var (number, label, bottom) in new[]
            { (2, "ChildStart", 120.6), (3, "ChildEnd", 98.6), (4, "ChildStart", 109.6), (5, "ChildEnd", 98.6) })
        {
            var page = doc.GetPage(number);
            var caption = page.GetWords().Single(w => w.Text == label);
            double y = page.Height - caption.Letters[0].StartBaseLine.Y;
            if (!black)
            {
                Assert.InRange(y - header, 44.7, 45.0);
                continue;
            }
            Assert.InRange(y - header, 46.7, 47.0);
            AssertFrame(page, Assert.Single(Frames(page)), 274.5, 560.85, header + 35.6, header + bottom);
            if (number == 3) continue;
            string neighbour = number switch { 2 => "Alder", 4 => "Birch", _ => "Grand" };
            var parent = page.GetWords().Single(w => w.Text == neighbour);
            double expected = number == 5 ? 115.1 : 47.1;
            // Allow the ascent difference when Tahoma is substituted.
            Assert.InRange(page.Height - parent.Letters[0].StartBaseLine.Y - header, expected - 0.9, expected + 0.2);
        }
    }

    // The stored R-018 SharedStore print uses 24 copies of the first row.
    // The first page has four grown placements. The next starts a new group of rows.
    [Fact]
    public async Task EachInvoiceHasOneBorderOutsideItsContent()
    {
        using var json = JsonDocument.Parse(Read("SharedInvoices.json"));
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = Enumerable.Repeat(json.RootElement.GetProperty("rows")[0], 24),
            subreports = json.RootElement.GetProperty("subreports")
        });
        var printed = await PrintedReport.RenderAsync(Read("SharedInvoices.rpt"), data);
        Assert.Empty(printed.Warnings);
        using var doc = PdfDocument.Open(printed.Pdf);
        Assert.Equal(6, doc.NumberOfPages);
        // The opposite side extends beyond the printable right margin.
        AssertEdge(printed, doc.GetPage(1), 560.85, 76, visible: false);
        Assert.Equal(24, doc.GetPages().Sum(p => Frames(p).Length));
        var first = doc.GetPage(1);
        var boxes = Frames(first);
        Assert.Equal(4, boxes.Length);
        for (int i = 0; i < 4; i++)
            AssertFrame(first, boxes[i], 274.5, 560.85, 70.6 + i * 144, 215.6 + i * 144);
    }

    // The wide and narrow controls from #139 have the same offset on both sides.
    [Theory]
    [InlineData(0, 10400)]
    [InlineData(3000, 4000)]
    public async Task ARepeatedFrameFollowsThePlacement(int left, int width)
    {
        var printed = await PrintChild(left, width);
        using var doc = PdfDocument.Open(printed.Pdf);
        var page = doc.GetPage(1);
        var frames = Frames(page);
        Assert.Equal(2, frames.Length);
        for (int i = 0; i < 2; i++)
            AssertFrame(page, frames[i], 34.5 + left / 20.0, 37.5 + (left + width) / 20.0, 95.6 + 244 * i, 325.6 + 244 * i);
    }

    // These shapes have no matching single, complete rectangle. Split frames are
    // covered in SplitSubreportFrameTests.
    [Theory]
    [InlineData("0", "#000000", "0")]
    [InlineData("1", "#000000", "0")]
    [InlineData("1", "#C04000", "1")]
    [InlineData("2", "#000000", "2")]
    [InlineData("3", "#000000", "3")]
    [InlineData("4", "#000000", "4")]
    public async Task OtherBordersKeepTheWritersOwnStrokes(string style, string color, string bottom)
    {
        var printed = await PrintChild(0, 10400, style, color, bottom);
        using var doc = PdfDocument.Open(printed.Pdf);
        var page = doc.GetPage(1);
        Assert.Empty(Frames(page));
        var lines = page.Paths.Where(p => p.IsStroked).Select(p => p.GetBoundingRectangle()!.Value);
        if (style == "0") Assert.Empty(lines);
        else Assert.Contains(lines, p => Math.Abs(p.Left - 36) < 0.01 && p.Height > 100);
    }

    [Theory]
    [InlineData(false, 3, 2)]
    [InlineData(true, 1, 0)]
    public async Task BlankChildFollowsTheStoredSuppression(bool suppress, int headings, int frames)
    {
        var printed = await PrintChild(0, 10400, count: 0, suppress: suppress);
        using var doc = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(doc.GetPages());
        Assert.Equal(headings, page.GetWords().Count(w => w.Text == "Customer"));
        Assert.Equal(frames, Frames(page).Length);
    }

    [Theory]
    [InlineData(0, 10400, false)]
    [InlineData(3000, 4000, true)]
    public async Task PrintableAreaClipsOnlyTheStrokeBeyondTheMargin(int left, int width, bool leftVisible)
    {
        var printed = await PrintChild(left, width);
        using var doc = PdfDocument.Open(printed.Pdf);
        var page = doc.GetPage(1);
        AssertEdge(printed, page, 34.5 + left / 20.0, 112, leftVisible);
        AssertEdge(printed, page, 37.5 + (left + width) / 20.0, 112, visible: true);
    }

    private static void AssertEdge(PrintedReport printed, Page page, double x, double y, bool visible)
    {
        using var raster = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, page.Number).Image);
        double scale = raster.Width / page.Width;
        int i = (int)(x * scale), j = (int)(y * scale);
        bool ink = Enumerable.Range(i - 1, 3).Any(px => raster.GetPixel(px, j).Red < 180);
        Assert.Equal(visible, ink);
    }

    private static async Task<PrintedReport> PrintChild(int left, int width, string style = "1",
        string color = "#000000", string? bottom = null, int count = 10, bool suppress = false)
    {
        var basic = Read("BasicSyntax.rpt");
        var main = ReportDocument.Open(basic);
        int details = main.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var inserted = ReportDocument.Open(main.InsertControl(new("", details, "Subreport", "Child",
            new(left, 300, width, 300)) { Report = basic, ReportName = "Child.rpt" }));
        var placement = inserted.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Subreport");
        var file = inserted.SetObjectFormat(new(new("", placement.FormatIndex!.Value), [
            new("LeftLine", style), new("RightLine", style), new("TopLine", style),
            new("BottomLine", bottom ?? style), new("BorderColor", color),
            new("SuppressBlankSubreport", suppress ? "true" : "false")
        ]));
        static Dictionary<string, object> Row(int n) => new()
        {
            ["customer.name"] = $"Row{n}", ["customer.account_code"] = $"C{n}",
            ["customer.tier"] = "B", ["customer.credit_limit"] = n
        };
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { Row(1), Row(2) },
            subreports = new Dictionary<string, object> { ["/1"] = Enumerable.Range(1, count).Select(Row) }
        });
        var printed = await PrintedReport.RenderAsync(file, data);
        Assert.Empty(printed.Warnings);
        return printed;
    }

    private static PdfRectangle[] Frames(Page page) => page.Paths.Where(p => p.IsStroked && !p.IsFilled)
        .Select(p => p.GetBoundingRectangle()!.Value).Where(p => p.Width > 1 && p.Height > 1)
        .OrderByDescending(p => p.Top).ToArray();

    private static void AssertFrame(Page page, PdfRectangle frame, double left, double right, double top, double bottom)
    {
        Assert.Equal(left, frame.Left, 2);
        Assert.Equal(right, frame.Right, 2);
        Assert.Equal(top, page.Height - frame.Top, 2);
        Assert.Equal(bottom, page.Height - frame.Bottom, 2);
    }
}
