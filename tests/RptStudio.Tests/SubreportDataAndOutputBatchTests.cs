using System.Data;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

// Shared Batch 3 acceptance tests (RM-8128, RM-8138, RM-8132):
// Bind equivalent parent and child rows through DataSet and JSON, verify child rows, totals,
// placements, and narrow-frame subreport clipping with zero visible ink past the frame edge.
public sealed class SubreportDataAndOutputBatchTests
{
    [Fact]
    public async Task GroupedSubreportDataSetAndJsonProduceIdenticalRowsTotalsAndPlacements()
    {
        byte[] template = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawingsSubreport.rpt"));

        using var ds = new DataSet("CustomerGroups");
        var customer = ds.Tables.Add("customer");
        customer.Columns.Add("account_code", typeof(string));
        customer.Columns.Add("name", typeof(string));
        customer.Columns.Add("country", typeof(string));
        customer.Columns.Add("tier", typeof(string));
        customer.Columns.Add("credit_limit", typeof(decimal));
        customer.Rows.Add("A01", "Alpha Supply", "Norway", "Key", 100.00m);
        customer.Rows.Add("B02", "Birch Trading", "Norway", "Standard", 50.00m);
        customer.Rows.Add("C03", "Cedar Works", "Sweden", "Key", -25.00m);

        var rows = new[]
        {
            new Dictionary<string, object> { ["customer.account_code"] = "A01", ["customer.name"] = "Alpha Supply", ["customer.country"] = "Norway", ["customer.tier"] = "Key", ["customer.credit_limit"] = 100.00m },
            new Dictionary<string, object> { ["customer.account_code"] = "B02", ["customer.name"] = "Birch Trading", ["customer.country"] = "Norway", ["customer.tier"] = "Standard", ["customer.credit_limit"] = 50.00m },
            new Dictionary<string, object> { ["customer.account_code"] = "C03", ["customer.name"] = "Cedar Works", ["customer.country"] = "Sweden", ["customer.tier"] = "Key", ["customer.credit_limit"] = -25.00m }
        };
        var jsonInput = JsonSerializer.SerializeToElement(new { rows, subreports = new Dictionary<string, object> { ["/1"] = rows } });

        var fromDataSet = await DataSetReport.RenderAsync(template, ds);
        var fromJson = await PrintedReport.RenderAsync(template, jsonInput);
        Assert.Empty(fromDataSet.Warnings);
        Assert.Empty(fromJson.Warnings);

        using var dsPdf = PdfDocument.Open(fromDataSet.Pdf);
        using var jsonPdf = PdfDocument.Open(fromJson.Pdf);
        Assert.Equal(jsonPdf.NumberOfPages, dsPdf.NumberOfPages);
        for (int p = 1; p <= jsonPdf.NumberOfPages; p++)
        {
            var dsWords = dsPdf.GetPage(p).GetWords().ToArray();
            var jsonWords = jsonPdf.GetPage(p).GetWords().ToArray();
            Assert.Equal(jsonWords.Length, dsWords.Length);
            for (int i = 0; i < jsonWords.Length; i++)
            {
                Assert.Equal(jsonWords[i].Text, dsWords[i].Text);
                Assert.InRange(dsWords[i].BoundingBox.Left, jsonWords[i].BoundingBox.Left - 0.05, jsonWords[i].BoundingBox.Left + 0.05);
                Assert.InRange(dsWords[i].BoundingBox.Bottom, jsonWords[i].BoundingBox.Bottom - 0.05, jsonWords[i].BoundingBox.Bottom + 0.05);
            }
        }

        string text = PrintedReport.ReadPage(fromDataSet.Pdf, 1).Text;
        Assert.Contains("100.00", text);
        Assert.Contains("50.00", text);
        Assert.Contains("-25.00", text);
        Assert.Contains("75.00", text);
    }

    [Fact]
    public async Task NarrowClippedSubreportMatchesThroughDataSetAndJsonWithZeroInkPastFrame()
    {
        byte[] basic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var main = ReportDocument.Open(basic);
        int footer = main.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        // Narrow 9000-twip (450 pt, x=36..486) placement of a 523 pt child report (same geometry as R-025-clip).
        byte[] template = main.InsertControl(new("", footer, "Subreport", "Sub1", new(0, 0, 9000, 2380))
        {
            Report = basic,
            ReportName = "Sub1"
        });

        using var mainDs = new DataSet("Main");
        var mainTable = mainDs.Tables.Add("customer");
        mainTable.Columns.Add("name", typeof(string));
        mainTable.Columns.Add("account_code", typeof(string));
        mainTable.Columns.Add("tier", typeof(string));
        mainTable.Columns.Add("credit_limit", typeof(decimal));
        mainTable.Rows.Add("M1", "B1", "A", 1m);
        mainTable.Rows.Add("M2", "B2", "A", 2m);

        using var childDs = new DataSet("Child");
        var childTable = childDs.Tables.Add("customer");
        childTable.Columns.Add("name", typeof(string));
        childTable.Columns.Add("account_code", typeof(string));
        childTable.Columns.Add("tier", typeof(string));
        childTable.Columns.Add("credit_limit", typeof(decimal));
        for (int i = 1; i <= 6; i++) childTable.Rows.Add("S" + i, "C" + i, "B", i * 11m);

        var fromDataSet = await DataSetReport.RenderAsync(template, mainDs, new Dictionary<string, DataSet> { ["/1"] = childDs });
        Assert.Empty(fromDataSet.Warnings);

        static Dictionary<string, object> Row(string name, string code, string tier, decimal limit) => new()
        {
            ["customer.name"] = name, ["customer.account_code"] = code, ["customer.tier"] = tier, ["customer.credit_limit"] = limit
        };
        var jsonInput = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { Row("M1", "B1", "A", 1m), Row("M2", "B2", "A", 2m) },
            subreports = new Dictionary<string, object>
            {
                ["/1"] = Enumerable.Range(1, 6).Select(i => Row("S" + i, "C" + i, "B", i * 11m)).ToArray()
            }
        });
        var fromJson = await PrintedReport.RenderAsync(template, jsonInput);
        Assert.Empty(fromJson.Warnings);

        using var dsPdf = PdfDocument.Open(fromDataSet.Pdf);
        using var jsonPdf = PdfDocument.Open(fromJson.Pdf);
        var dsPage = Assert.Single(dsPdf.GetPages());
        var jsonPage = Assert.Single(jsonPdf.GetPages());

        // Both DataSet and JSON produce identical words, including clipped right-edge columns in PDF stream.
        var dsWords = dsPage.GetWords().Select(w => w.Text).ToArray();
        var jsonWords = jsonPage.GetWords().Select(w => w.Text).ToArray();
        Assert.Equal(jsonWords, dsWords);
        Assert.Contains("Function", dsWords);
        Assert.Contains("11.00", dsWords);
        Assert.Contains("66.00", dsWords);

        // Visually, every pixel strictly past the 486 pt right edge inside the subreport vertical span is white.
        using var raster = SKBitmap.Decode(PrintedReport.ReadPage(fromDataSet.Pdf, 1).Image);
        double scale = raster.Width / dsPage.Width;
        int xStart = (int)Math.Ceiling(487 * scale);
        int xEnd = Math.Min(raster.Width, (int)Math.Floor(560 * scale));
        int yStart = (int)Math.Ceiling(136 * scale);
        int yEnd = Math.Min(raster.Height, (int)Math.Floor(235 * scale));
        for (int y = yStart; y < yEnd; y++)
            for (int x = xStart; x < xEnd; x++)
            {
                var px = raster.GetPixel(x, y);
                Assert.True(px.Red > 240 && px.Green > 240 && px.Blue > 240,
                    $"Unexpected visible ink past 486 pt subreport frame at ({x}, {y}): {px}");
            }
    }

    [Fact]
    public async Task ClippedSubreportDropShadowDoesNotLeakPastFrameEdge()
    {
        byte[] basic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var childDoc = ReportDocument.Open(basic);
        var rightField = childDoc.Layout.Sections
            .Single(s => s.Name == "Details")
            .Objects.OrderByDescending(o => o.Bounds.Left)
            .First();
        byte[] shadowedChild = childDoc.SetObjectFormat(new(new("", rightField.FormatIndex!.Value), [new("DropShadow", Value: "true")]));

        var main = ReportDocument.Open(basic);
        int footer = main.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        byte[] template = main.InsertControl(new("", footer, "Subreport", "SubShadow", new(0, 0, 9000, 2380))
        {
            Report = shadowedChild,
            ReportName = "SubShadow"
        });

        using var ds = new DataSet("Cust");
        var t = ds.Tables.Add("customer");
        t.Columns.Add("name", typeof(string));
        t.Columns.Add("account_code", typeof(string));
        t.Columns.Add("tier", typeof(string));
        t.Columns.Add("credit_limit", typeof(decimal));
        t.Rows.Add("Row1", "C1", "A", 11m);
        t.Rows.Add("Row2", "C2", "A", 22m);

        var printed = await DataSetReport.RenderAsync(template, ds);
        Assert.Empty(printed.Warnings);

        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        using var raster = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, 1).Image);
        double scale = raster.Width / page.Width;
        int xStart = (int)Math.Ceiling(487 * scale);
        int xEnd = Math.Min(raster.Width, (int)Math.Floor(560 * scale));
        int yStart = (int)Math.Ceiling(136 * scale);
        int yEnd = Math.Min(raster.Height, (int)Math.Floor(235 * scale));
        for (int y = yStart; y < yEnd; y++)
            for (int x = xStart; x < xEnd; x++)
            {
                var px = raster.GetPixel(x, y);
                Assert.True(px.Red > 240 && px.Green > 240 && px.Blue > 240,
                    $"Drop shadow leaked past 486 pt subreport frame at ({x}, {y}): {px}");
            }
    }

    [Fact]
    public async Task MainReportWideColouredBarIsNotClippedWhenReportHasSubreport()
    {
        byte[] basic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(basic);
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        byte[] withSub = doc.InsertControl(new("", footer, "Subreport", "SubBar", new(0, 400, 4000, 800))
        {
            Report = basic,
            ReportName = "SubBar"
        });
        var doc2 = ReportDocument.Open(withSub);
        int header = doc2.Layout.Sections.ToList().FindIndex(s => s.Name == "Page header");
        // Wide empty filled banner (0..10400 twips = 520 pt) extending well past the 4000-twip subreport.
        byte[] withBar = doc2.InsertControl(new("", header, "Text", "WideBanner", new(0, 0, 10400, 260)) { Text = "" });
        var doc3 = ReportDocument.Open(withBar);
        var banner = doc3.Layout.Sections[header].Objects.Single(o => o.Name == "WideBanner");
        byte[] template = doc3.SetObjectFormat(new(new("", banner.FormatIndex!.Value), [new("BackColor", Value: "#0000CC")]));

        using var ds = new DataSet("Cust");
        var t = ds.Tables.Add("customer");
        t.Columns.Add("name", typeof(string));
        t.Columns.Add("account_code", typeof(string));
        t.Columns.Add("tier", typeof(string));
        t.Columns.Add("credit_limit", typeof(decimal));
        t.Rows.Add("Row1", "C1", "A", 11m);

        var printed = await DataSetReport.RenderAsync(template, ds);
        Assert.Empty(printed.Warnings);

        using var pdf = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(pdf.GetPages());
        using var raster = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, 1).Image);
        double scale = raster.Width / page.Width;
        int bluePixels = 0;
        int xStart = (int)Math.Ceiling(500 * scale);
        int xEnd = Math.Min(raster.Width, (int)Math.Floor(545 * scale));
        int yStart = (int)Math.Ceiling(36 * scale);
        int yEnd = Math.Min(raster.Height, (int)Math.Floor(100 * scale));
        for (int y = yStart; y < yEnd; y++)
            for (int x = xStart; x < xEnd; x++)
            {
                var px = raster.GetPixel(x, y);
                if (px.Blue > 150 && px.Red < 60 && px.Green < 60) bluePixels++;
            }
        Assert.True(bluePixels > 50, $"Expected main report wide coloured bar to remain unclipped past x=500 pt, found {bluePixels} blue pixels.");
    }
}
