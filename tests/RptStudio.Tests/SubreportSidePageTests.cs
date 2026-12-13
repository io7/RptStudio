using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class SubreportSidePageTests
{
    // In the two fit-*-narrow prints from #139, the last formula starts at
    // 36 + 150 + 460 = 646 pt. Subtract the 594.95 pt paper width, then add
    // the column width of 63.35 pt to find its right edge on page two.
    [Theory]
    [InlineData(3000, false)]
    [InlineData(3000, true)]
    [InlineData(3040, false)]
    public async Task TheLastColumnUsesTheNextSheet(int left, bool border)
    {
        var report = await Print(left, 4000, border);
        using var pdf = PdfDocument.Open(report.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        var main = pdf.GetPage(1);
        var side = pdf.GetPage(2);
        var values = side.GetWords().ToList();
        Assert.Equal(24, values.Count);
        Assert.Equal(2, values.Count(w => w.Text == "Function"));
        Assert.DoesNotContain(values, w => w.Text.Contains("Kid", StringComparison.Ordinal));
        Assert.Equal(2, main.GetWords().Count(w => w.Text == "Kid01"));
        Assert.Equal(2, main.GetWords().Count(w => w.Text == "Kid10"));
        Assert.DoesNotContain(side.Paths, p => p.IsFilled || p.IsStroked);
        Assert.Equal(main.Width, side.Width);
        Assert.Equal(main.Height, side.Height);
        double right = 114.40 + (left - 3000) / 20.0;
        foreach (var word in values.Where(w => w.Text.Contains('.') || w.Text.Contains(',')))
            Assert.InRange(word.BoundingBox.Right, right - 0.04, right + 0.04);
        Assert.Equal(2, values.Count(w => w.Text.Replace(',', '.') == "10.00"));
    }

    [Fact]
    public async Task TwoFarColumnsShareOneContinuationPerPage()
    {
        var report = await Print(4000, 4000, false);
        using var pdf = PdfDocument.Open(report.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        var words = pdf.GetPage(2).GetWords().Select(w => w.Text).ToList();
        Assert.Equal(2, words.Count(w => w == "nested"));
        Assert.Equal(2, words.Count(w => w == "Function"));
        Assert.Equal(20, words.Count(w => w == "Low"));
    }

    [Fact]
    public async Task AFormulaOnTheNextSheetKeepsItsCalculation()
    {
        var report = await Print(3000, 4000, false, high: true);
        using var pdf = PdfDocument.Open(report.Pdf);
        var values = pdf.GetPage(2).GetWords().Select(w => w.Text.Replace(",", "")).ToArray();
        Assert.Equal(2, values.Count(v => v == "300000.00"));
        Assert.DoesNotContain("150000.00", values);
    }

    [Theory]
    [InlineData(0, 10400)]
    [InlineData(0, 4000)]
    [InlineData(1200, 4000)]
    public async Task CrossingOnlyTheChildEdgeDoesNotAddASheet(int left, int width)
    {
        var report = await Print(left, width, false);
        using var pdf = PdfDocument.Open(report.Pdf);
        Assert.Single(pdf.GetPages());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChildInkStopsAtTheFrameIncludingCurrencyFields(bool currency)
    {
        var printed = await Print(3000, 4000, false, currency: currency);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = pdf.GetPage(1);
        var amounts = page.GetWords().Where(w => w.BoundingBox.Left > 400 &&
            w.BoundingBox.Left < 420 && w.Text.Replace(',', '.').Contains("1.00", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, amounts.Length);
        using var image = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, 1).Image);
        double scale = image.Width / page.Width;
        foreach (var word in amounts)
        {
            Assert.Equal(currency, word.Text.StartsWith('$'));
            var box = word.BoundingBox;
            int top = (int)((page.Height - box.Top) * scale);
            int bottom = (int)((page.Height - box.Bottom) * scale);
            for (int y = top; y <= bottom; y++)
                for (int x = (int)(390 * scale); x < (int)(510 * scale); x++)
                    Assert.True(image.GetPixel(x, y).Red > 220, $"Ink outside the child at ({x}, {y})");
        }
    }

    [Fact]
    public async Task RightAlignedHeadingDoesNotOverprintTheFrame()
    {
        var printed = await Print(0, 10400, true);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        using var image = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, 1).Image);
        double scale = image.Width / page.Width;
        int x = (int)(557.5 * scale);
        var headers = page.GetWords().Where(w => w.Text == "Function").Skip(1).ToArray();
        Assert.Equal(2, headers.Length);
        foreach (var header in headers)
        {
            var box = header.BoundingBox;
            Assert.True(box.Right > 557.5);
            int top = (int)((page.Height - box.Top) * scale);
            int bottom = (int)((page.Height - box.Bottom) * scale);
            // The preview raster rounds its output dimensions. Find the stroke
            // just above the text and check for gaps at the same x below.
            int column = Enumerable.Range(x - 1, 3).MinBy(i => image.GetPixel(i, top - 4).Red);
            byte black = image.GetPixel(column, top - 4).Red;
            Assert.True(black < 128);
            for (int y = top; y <= bottom; y++)
                Assert.Equal(black, image.GetPixel(column, y).Red);
        }
    }

    [Fact]
    public async Task AHiddenChildDoesNotCreateABlankSheet()
    {
        var printed = await Print(3000, 4000, true, suppress: true);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Single(pdf.GetPages());
    }

    [Fact]
    public async Task EachParentPageIsFollowedByItsOwnColumns()
    {
        var printed = await Print(3000, 4000, true, parents: 5);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.True(pdf.NumberOfPages >= 4);
        Assert.Equal(0, pdf.NumberOfPages % 2);
        int total = 0;
        for (int n = 1; n <= pdf.NumberOfPages; n += 2)
        {
            int copies = pdf.GetPage(n).GetWords().Count(w => w.Text == "Kid01");
            Assert.True(copies > 0);
            Assert.Equal(copies, pdf.GetPage(n + 1).GetWords().Count(w => w.Text.Replace(',', '.') == "10.00"));
            total += copies;
        }
        Assert.Equal(5, total);
    }

    private static async Task<PrintedReport> Print(int left, int width, bool border, bool high = false,
        bool currency = false, bool suppress = false, int parents = 2)
    {
        var basic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var main = ReportDocument.Open(basic);
        int details = main.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var child = basic;
        if (currency)
        {
            var amount = main.Layout.Sections[details].Objects.Single(o => o.Name == "DetCreditLimit");
            child = main.SetObjectFormat(new(new("", amount.FormatIndex!.Value), [
                new("SystemDefaults", "false"), new("CurrencySymbolType", "2"),
                new("CurrencySymbol", "$", Formula: "If CurrentFieldValue > 0 Then \"$\" Else \"kr\"", Syntax: "Crystal"),
                new("CurrencyPosition", "0")
            ]));
        }
        var inserted = main.InsertControl(new("", details, "Subreport", "Child",
            new(left, 300, width, 300)) { Report = child, ReportName = "Child.rpt" });
        if (border)
        {
            var doc = ReportDocument.Open(inserted);
            var placement = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Subreport");
            inserted = doc.SetObjectFormat(new(new("", placement.FormatIndex!.Value), [
                new("LeftLine", "1"), new("RightLine", "1"), new("TopLine", "1"), new("BottomLine", "1"),
                new("SuppressBlankSubreport", suppress ? "true" : "false")
            ]));
        }
        static Dictionary<string, object> Row(string name, int n) => new()
        {
            ["customer.name"] = name, ["customer.account_code"] = "K" + name[^2..],
            ["customer.tier"] = "B", ["customer.credit_limit"] = n,
            ["customer.currency_code"] = "USD", ["customer.is_active"] = true
        };
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = Enumerable.Range(1, parents).Select(i => Row($"Parent{i:00}", i * 1000)),
            subreports = new Dictionary<string, object>
            {
                ["/1"] = Enumerable.Range(1, suppress ? 0 : 10).Select(i => Row($"Kid{i:00}", high && i == 1 ? 150000 : i))
            }
        });
        var printed = await PrintedReport.RenderAsync(inserted, data);
        Assert.Empty(printed.Warnings);
        return printed;
    }
}
