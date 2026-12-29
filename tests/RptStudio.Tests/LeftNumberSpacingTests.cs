using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class LeftNumberSpacingTests
{
    private static byte[] SharedInvoices() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt"));

    private static async Task<Dictionary<string, (double Left, double Right)>> InvoiceEdges(byte[] report)
    {
        using var rows = JsonDocument.Parse("""
            {
              "rows": [{"customer.customer_id": 1, "customer.name": "Alder", "customer.account_code": "A"}],
              "subreports": {"/1": [
                {"invoice.invoice_id": 11, "invoice.customer_id": 1, "invoice.amount_gross": 17},
                {"invoice.invoice_id": -12, "invoice.customer_id": 1, "invoice.amount_gross": -29},
                {"invoice.invoice_id": 0, "invoice.customer_id": 1, "invoice.amount_gross": 41}
              ]}
            }
            """);
        var output = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Empty(output.Warnings);
        using var pdf = PdfDocument.Open(output.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).ToArray();
        return words.GroupBy(w => w.Text.Trim()).ToDictionary(g => g.Key,
            g => (g.First().BoundingBox.Left, g.First().BoundingBox.Right));
    }

    [Fact]
    public async Task LeftAlignedInvoiceIdsLeaveRoomForTheSign()
    {
        var edges = await InvoiceEdges(SharedInvoices());
        // The space in the archived Crystal export advances 2.066 pt at 6.6 pt in Tahoma.
        // A substitute font can have a different space width.
        Assert.InRange(edges["11"].Left - edges["-12"].Left, 1.4, 2.5);
        Assert.Equal(edges["11"].Left, edges["0"].Left, 1);
        Assert.InRange(Math.Abs(edges["17.00"].Right - edges["-29.00"].Right), 0, 0.15);
    }

    [Fact]
    public async Task AGroupedNumberInTheMainDetailsKeepsItsSeparators()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var amount = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetCreditLimit");
        var report = doc.SetObjectFormat(new(new("", amount.FormatIndex!.Value), [
            new("Alignment", "1"), new("SystemDefaults", "false"), new("Negative", "1"),
            new("DecimalPlaces", "2"), new("Rounding", "9"), new("CurrencySymbolType", "0"),
            new("Thousands", "true"), new("ThousandsSymbol", ","), new("DecimalSymbol", "."), new("LeadingZero", "true")
        ]));
        using var rows = JsonDocument.Parse("""
            [
              {"customer.name":"Ash","customer.tier":"A","customer.credit_limit":1234.56,"customer.account_code":"K1"},
              {"customer.name":"Elm","customer.tier":"B","customer.credit_limit":-2345.67,"customer.account_code":"K2"}
            ]
            """);
        var output = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Empty(output.Warnings);
        using var pdf = PdfDocument.Open(output.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).ToArray();
        double Left(string text) => words.First(w => w.Text.Trim() == text).BoundingBox.Left;
        Assert.InRange(Left("1,234.56") - Left("-2,345.67"), 1.4, 4);
    }

    private static byte[] FormatId(string alignment, string negative = "1", string decimals = "0", string? rounding = null)
    {
        var doc = ReportDocument.Open(SharedInvoices());
        var child = doc.Layout.Subreports.Single();
        var id = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SubInvoiceId");
        return doc.SetObjectFormat(new(new(child.Id, id.FormatIndex!.Value), [
            new("Alignment", alignment), new("SystemDefaults", "false"), new("Negative", negative),
            new("DecimalPlaces", decimals), new("Rounding", rounding ?? (decimals == "0" ? "11" : "9")),
            new("CurrencySymbolType", "0"), new("Thousands", "false"), new("LeadingZero", "true")
        ]));
    }

    [Theory]
    [InlineData("9")]
    [InlineData("11")]
    public async Task PlainDecimalUsesASpaceBeforePositiveValuesAndZero(string rounding)
    {
        var edges = await InvoiceEdges(FormatId("1", decimals: "2", rounding: rounding));
        Assert.InRange(edges["11.00"].Left - edges["-12.00"].Left, 1.4, 2.5);
        Assert.Equal(edges["11.00"].Left, edges["0.00"].Left, 1);
    }

    [Theory]
    [InlineData("0", "12")]
    [InlineData("2", "12-")]
    [InlineData("3", "(12)")]
    public async Task OtherSignStylesKeepTheirLeftEdge(string negative, string expected)
    {
        var edges = await InvoiceEdges(FormatId("1", negative));
        Assert.Equal(edges["11"].Left, edges[expected].Left, 1);
    }

    [Fact]
    public async Task RightAlignedInvoiceIdsKeepTheirRightEdge()
    {
        var edges = await InvoiceEdges(FormatId("3"));
        Assert.InRange(Math.Abs(edges["11"].Right - edges["-12"].Right), 0, 0.15);
    }
}
