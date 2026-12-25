using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class SubreportEdgeTests
{
    // R-014/sap/rs-footer-after.pdf hides the last three amounts. In rs-details-after.pdf
    // the last digit is clipped in both placements. The PDFs still contain the full values.
    [Theory]
    [InlineData("Report footer", 0, 10000, 0, 2)]
    [InlineData("Details", 0, 10400, 0, 2)]
    // Additional controls for repeated rows, shifts and siblings in both orders.
    [InlineData("Details", 0, 10400, 0, 17)]
    [InlineData("Details", 240, 10400, 10000, 2)]
    [InlineData("Details", 0, 10000, 11000, 2)]
    [InlineData("Details", 0, 11000, 10000, 2)]
    public async Task OnlyTheChildAmountIsClippedAtItsOwnEdge(string band, int left, int width, int siblingWidth, int rows)
    {
        var basic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var main = ReportDocument.Open(basic);
        int Section(string name) => main.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        bool details = band == "Details";
        var file = main.InsertControl(new("", Section(band), "Subreport", "First",
            new(left, details ? 240 : 0, width, details ? 300 : 400)) { Report = basic, ReportName = "First.rpt" });
        static Dictionary<string, object> Row(string name, int limit) => new()
        {
            ["customer.name"] = name, ["customer.account_code"] = (name[0] == 'M' ? "B" : "C") + name[1],
            ["customer.tier"] = name[0] == 'M' ? "A" : "B", ["customer.credit_limit"] = limit
        };
        var children = new Dictionary<string, object> { ["/1"] = new[] { Row("S1", 11), Row("S2", 22), Row("S3", 33) } };
        if (siblingWidth > 0)
        {
            file = ReportDocument.Open(file).InsertControl(new("", Section("Report footer"), "Subreport", "Second",
                new(0, 0, siblingWidth, 400)) { Report = basic, ReportName = "Second.rpt" });
            children["/2"] = new[] { Row("S1", 51), Row("S2", 62), Row("S3", 73) };
        }
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = Enumerable.Range(0, rows).Select(i => i == 1 ? Row("M2", 2) : Row("M1", 1)),
            subreports = children
        });
        var printed = await PrintedReport.RenderAsync(file, data);
        Assert.Empty(printed.Warnings);
        using var document = PdfDocument.Open(printed.Pdf);
        Assert.Equal(rows > 2, document.NumberOfPages > 1);
        var values = new List<string>();
        foreach (var page in document.GetPages())
        {
            using var raster = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, page.Number).Image);
            var scale = raster.Width / page.Width;
            foreach (var word in page.GetWords().Where(w => w.BoundingBox.Left > 500))
            {
                string value = word.Text.Replace(',', '.');
                if (!value.EndsWith(".00", StringComparison.Ordinal)) continue;
                values.Add(value);
                var (offset, span) = value switch
                {
                    "1.00" or "2.00" => (0, 11000),
                    "51.00" or "62.00" or "73.00" => (0, siblingWidth),
                    _ => (left, width)
                };
                // The value and alignment stay the same. Only the ink past the right edge goes away.
                double end = 559.35 + offset / 20d;
                Assert.InRange(word.BoundingBox.Right, end - 1, end + 1);
                bool Ink(double start, double limit) =>
                    HasInk(raster, scale, page.Height, word.BoundingBox, start, limit);
                Assert.Equal(span >= 10400, Ink(end - 15, end - 5));
                Assert.Equal(span > 10400, Ink(end - 2.5, end + 1));
            }
        }
        int copies = details ? rows : 1;
        var expected = Enumerable.Repeat("1.00", rows - 1).Append("2.00")
            .Concat(Enumerable.Repeat(new[] { "11.00", "22.00", "33.00" }, copies).SelectMany(x => x));
        if (siblingWidth > 0) expected = expected.Concat(["51.00", "62.00", "73.00"]);
        Assert.Equal(expected.Order(), values.Order());
    }

    // SP40 SapGroupedSub and SapSubFooters both start from LinkedCountedChild.
    // The PDF contains all the amounts, but each child clips at x=526 pt.
    // A formula that runs while the pages print marks the frame. The amounts are cut off at it as with the fixed color.
    // Before a print with a field that can grow by formula, the heights are measured in a print of its own.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFormulaForTheFrameKeepsItsEdge(bool measured)
    {
        byte[] basic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var main = ReportDocument.Open(basic);
        // A subreport with a box past its edge is always cut off, whatever its frame has.
        var child = main;
        while (child.Layout.Sections.SelectMany(s => s.Objects).FirstOrDefault(o => o.Kind == "Box") is { } box) child = ReportDocument.Open(child.DeleteControl(box.Id));
        // Only a row with nothing but fields is measured.
        main = ReportDocument.Open(main.InsertControl(new("", main.Layout.Sections.ToList().FindIndex(s => s.Name == (measured ? "Report footer" : "Details")), "Subreport", "First",
            new(0, measured ? 0 : 240, 10000, 300)) { Report = child.SaveDesign(new()), ReportName = "First.rpt" }));
        if (measured)
        {
            var field = main.Layout.Sections.Single(s => s.Name == "Details").Objects.First(o => o.Kind == "Field" && o.FormatIndex != null);
            main = ReportDocument.Open(main.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("CanGrow", Formula: "{customer.credit_limit} > 0", Syntax: "Crystal")])));
        }
        int index = main.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "First").FormatIndex!.Value;
        static Dictionary<string, object> Row(string name, int limit) => new() { ["customer.name"] = name, ["customer.account_code"] = name, ["customer.tier"] = "A", ["customer.credit_limit"] = limit };
        var data = JsonSerializer.SerializeToElement(new { rows = new[] { Row("M1", 1), Row("M2", 2) }, subreports = new Dictionary<string, object> { ["/1"] = new[] { Row("S1", 11), Row("S2", 22) } } });
        async Task<string> Image(params PropertyEdit[] edits)
        {
            var print = await PrintedReport.RenderAsync(edits.Length == 0 ? main.SaveDesign(new()) : main.SetObjectFormat(new(new("", index), edits)), data);
            Assert.Empty(print.Warnings);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(PrintedReport.ReadPage(print.Pdf, 1).Image));
        }
        string expected = await Image(new PropertyEdit("BackColor", "#FFFF00"));
        Assert.NotEqual(await Image(), expected);
        Assert.Equal(expected, await Image(new PropertyEdit("BackColor", Formula: "If PageNumber = 1 Then crYellow Else crRed", Syntax: "Crystal")));
    }

    [Fact]
    public async Task LinkedGroupClipsTheChildAmountInEveryFrameAndKeepsParentInk()
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedCountedChild.rpt"));
        static Dictionary<string, object> Row(string name, string link, int amount) => new()
        {
            ["customer.name"] = name, ["customer.tier"] = "A",
            ["customer.account_code"] = link, ["customer.credit_limit"] = amount
        };
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { Row("First", "A01", 1), Row("Second", "B02", 2) },
            subreports = new Dictionary<string, object> { ["/1"] = new[] { Row("South", "B02", 200), Row("North", "A01", 100) } }
        });
        var printed = await PrintedReport.RenderAsync(file, data);
        Assert.Empty(printed.Warnings);
        using var document = PdfDocument.Open(printed.Pdf);
        var page = Assert.Single(document.GetPages());
        using var raster = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, 1).Image);
        var amounts = page.GetWords().Where(w => w.BoundingBox.Left > 530 && w.Text.Replace(',', '.').EndsWith(".00", StringComparison.Ordinal))
            .OrderByDescending(w => w.BoundingBox.Top).ToArray();
        Assert.Equal(new[] { "1.00", "100.00", "2.00", "200.00" }, amounts.Select(w => w.Text.Replace(',', '.')));
        Assert.Equal(new[] { true, false, true, false }, amounts.Select(word =>
            HasInk(raster, raster.Width / page.Width, page.Height, word.BoundingBox, 530, 560)));
    }

    // The unequal, side-by-side placements have no measured clipping rule.
    // On main the wider placement's amounts end at 276 pt, beyond its frame at 266.
    [Fact]
    public async Task TwoPlacementsSharingOneGroupedChildKeepTheWiderAmountsVisible()
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedGroupDrawings.rpt"));
        using var data = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedGroupDrawings.json")));
        var print = await PrintedReport.RenderAsync(file, data.RootElement);
        using var pdf = PdfDocument.Open(print.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var amounts = page.GetWords().Where(w => w.BoundingBox.Right is > 275 and < 277
            && w.Text.Replace(',', '.') is "50.00" or "100.00" or "-25.00").ToArray();
        Assert.Equal(6, amounts.Length);
        using var raster = SKBitmap.Decode(PrintedReport.ReadPage(print.Pdf, 1).Image);
        Assert.All(amounts, w => Assert.True(HasInk(raster, raster.Width / page.Width, page.Height, w.BoundingBox, 267, 276)));
    }

    // This left-aligned gallery caption still has no matching reference print.
    // The gallery stores default margins and no printer, so it prints with 18 pt margins.
    [Fact]
    public async Task ANarrowGalleryCaptionKeepsItsExistingInk()
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ComponentGallery.rpt"));
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new { CustomerID = 1, CustomerName = "Parent", CustomerCity = "City", CustomerBalance = 10 } }
        });
        var printed = await PrintedReport.RenderAsync(file, data);
        AssertVisible(printed, "ID", 65, 76);
    }

    private static void AssertVisible(PrintedReport printed, string expected, double left, double right)
    {
        using var document = PdfDocument.Open(printed.Pdf);
        var page = document.GetPage(1);
        var words = page.GetWords().Where(w => w.Text.Replace(',', '.') == expected &&
            w.BoundingBox.Left >= left && w.BoundingBox.Right <= right + 1).ToList();
        Assert.NotEmpty(words);
        using var raster = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, page.Number).Image);
        Assert.All(words, w => Assert.True(HasInk(raster, raster.Width / page.Width, page.Height, w.BoundingBox, left, right)));
    }

    private static bool HasInk(SKBitmap raster, double scale, double height, PdfRectangle box, double start, double limit)
    {
        for (int y = (int)((height - box.Top) * scale); y < (height - box.Bottom) * scale; y++)
            for (int x = (int)Math.Ceiling(start * scale); x < limit * scale; x++)
                if (raster.GetPixel(x, y).Red < 180) return true;
        return false;
    }
}
