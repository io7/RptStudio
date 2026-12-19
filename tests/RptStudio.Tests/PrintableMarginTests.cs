using System.Text.Json;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintableMarginTests
{
    // The archived BasicSyntax page has width 594.95 pt before PDF truncation.
    // Its header fill ends at 559.35 pt. The printable area cuts it at 558.95 pt.
    [Theory]
    [InlineData(1)]
    [InlineData(94)]
    public async Task RepeatedHeaderStopsAtTheMarginWithoutResizingItsColumns(int count)
    {
        var contents = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var rows = Enumerable.Range(1, count).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = $"Name{i}", ["customer.account_code"] = $"N{i}",
            ["customer.credit_limit"] = 10 + i, ["customer.tier"] = "A"
        });
        var result = await PrintedReport.RenderAsync(contents, JsonSerializer.SerializeToElement(new { rows }));
        using var raw = PdfDocument.Open(result.Pdf);
        using var visible = PdfDocument.Open(result.Pdf, new ParsingOptions { ClipPaths = true });
        Assert.Equal(count > 1, raw.NumberOfPages > 1);
        foreach (var page in raw.GetPages())
        {
            static double Right(UglyToad.PdfPig.Content.Page p)
            {
                var fill = Assert.Single(p.Paths.Where(x => x.IsFilled && x.GetBoundingRectangle() is { Width: > 500 }));
                var box = fill.GetBoundingRectangle()!.Value;
                Assert.Equal(36, box.Left, 2);
                Assert.Equal(15, box.Height, 2);
                return box.Right;
            }
            Assert.Equal(559.35, Right(page), 2);
            Assert.Equal(558.95, Right(visible.GetPage(page.Number)), 2);
        }
    }
}
