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

    // These shapes and split frames have no matching single, complete rectangle.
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

    [Fact]
    public async Task SplitFramesKeepTheirOpenEdges()
    {
        var printed = await PrintChild(0, 10400, count: 75);
        using var doc = PdfDocument.Open(printed.Pdf);
        Assert.True(doc.NumberOfPages > 1);
        Assert.All(doc.GetPages(), page => Assert.Empty(Frames(page)));
        Assert.Contains(doc.GetPage(1).Paths, path => path.IsStroked);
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
