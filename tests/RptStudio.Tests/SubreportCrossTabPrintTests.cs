using System.Globalization;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class SubreportCrossTabPrintTests
{
    private static readonly byte[] Invoice = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));

    private static string Region(int n) => "R" + n.ToString("00", CultureInfo.InvariantCulture);

    private static async Task<PdfDocument> Print(int count, int offset)
    {
        var parent = ReportDocument.Open(ReportDocument.CreateBlank());
        var file = parent.InsertControl(new("", 0, "Subreport", "Child", new(offset, 0, 9000, 1500))
            { Report = Invoice, ReportName = "Child.rpt" });
        var child = ReportDocument.Open(file).Layout.Subreports.Single();
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new { Id = 1 } },
            reportDate = "2026-12-07",
            subreports = new Dictionary<string, object>
            {
                [child.Id] = Enumerable.Range(1, count).Reverse().Select(n => new Dictionary<string, object>
                {
                    ["@AgingBucket"] = "Current", ["name"] = Region(n),
                    ["amount_gross"] = n + 0.25m, ["invoice_id"] = n
                })
            }
        });
        var printed = await PrintedReport.RenderAsync(file, data);
        Assert.Empty(printed.Warnings);
        return PdfDocument.Open(printed.Pdf);
    }

    [Fact]
    public async Task TwoChildrenKeepTheirOwnColumnsAndTotalsOnTheSameSheet()
    {
        byte[] file = ReportDocument.CreateBlank();
        var reports = new Dictionary<string, object>();
        foreach (var (name, left, top, count) in new[] { ("North", 0, 0, 12), ("South", 600, 3400, 13) })
        {
            file = ReportDocument.Open(file).InsertControl(new("", 0, "Subreport", name, new(left, top, 9000, 3100))
                { Report = Invoice, ReportName = name + ".rpt" });
            var child = ReportDocument.Open(file).Layout.Subreports.Last();
            reports.Add(child.Id, Enumerable.Range(1, count).Select(n => new Dictionary<string, object>
            {
                ["@AgingBucket"] = "Current", ["name"] = name[0] + Region(n),
                ["amount_gross"] = n, ["invoice_id"] = n
            }));
        }
        var data = JsonSerializer.SerializeToElement(new { rows = new[] { new { Id = 1 } }, subreports = reports });
        var printed = await PrintedReport.RenderAsync(file, data);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(2, pdf.NumberOfPages);
        var page = pdf.GetPage(2);
        var words = page.GetWords().ToArray();
        Assert.All(words, w => Assert.InRange(w.BoundingBox.Right, 0, page.Width));
        var north = Assert.Single(words, w => w.Text == "NR12");
        var south = Assert.Single(words, w => w.Text == "SR13");
        Assert.True(north.BoundingBox.Bottom > south.BoundingBox.Top);
        Assert.Equal(2, words.Count(w => w.Text == "78.00"));
        Assert.Equal(2, words.Count(w => w.Text == "91.00"));
    }

    [Theory]
    [InlineData(3, 0)]
    [InlineData(12, 0)]
    [InlineData(12, 600)]
    [InlineData(21, 360)]
    public async Task PrintEveryRegionAndBothGrandTotalsInTheParent(int count, int offset)
    {
        using var pdf = await Print(count, offset);
        if (count == 3) Assert.Equal(1, pdf.NumberOfPages);
        else Assert.True(pdf.NumberOfPages >= 2);
        var headers = new List<string>();
        foreach (var page in pdf.GetPages())
        {
            var words = page.GetWords().ToArray();
            Assert.All(words, word => Assert.InRange(word.BoundingBox.Right, 0, page.Width));
            var names = words.Where(w => w.Text.StartsWith('R') && w.Text.Length == 3 && char.IsDigit(w.Text[1]))
                .OrderBy(w => w.BoundingBox.Left).Select(w => w.Text).ToArray();
            headers.AddRange(names);
            var boundaries = page.Paths.Where(p => p.IsStroked).ToArray();
            Assert.NotEmpty(boundaries);
            Assert.All(boundaries, p => Assert.Equal(0, p.LineWidth));
            foreach (string name in names)
            {
                var n = int.Parse(name.AsSpan(1), CultureInfo.InvariantCulture);
                Assert.Equal(2, words.Count(w => w.Text == (n + 0.25m).ToString("0.00", CultureInfo.InvariantCulture)));
            }
        }
        Assert.Equal(Enumerable.Range(1, count).Select(Region), headers);
        string sum = (count * (count + 1) / 2 + count * 0.25m).ToString("0.00", CultureInfo.InvariantCulture);
        var last = pdf.GetPage(pdf.NumberOfPages).GetWords().Select(w => w.Text).ToArray();
        Assert.Equal(2, last.Count(w => w == sum));
        Assert.Equal(2, last.Count(w => w == count.ToString(CultureInfo.InvariantCulture)));
    }
}
