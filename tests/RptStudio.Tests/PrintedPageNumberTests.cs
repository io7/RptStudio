using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintedPageNumberTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(61, 0)]
    [InlineData(112, 0)]
    [InlineData(5, 10)]
    [InlineData(1, 75)]
    [InlineData(2, 75)]
    public async Task NativeFieldsUseTheSameCountInTheBodyAndPageFooter(int parents, int children)
    {
        var result = await Print(parents, children);
        using var doc = PdfDocument.Open(result.Pdf);
        if (children > 0 || parents > 1) Assert.True(doc.NumberOfPages > 1);
        foreach (var page in doc.GetPages())
        {
            // One page footer per page plus the report header and report footer.
            int n = page.Number, m = doc.NumberOfPages;
            int expected = 1 + (n == 1 ? 1 : 0) + (n == m ? 1 : 0);
            var fields = Labels(ContentOrderTextExtractor.GetText(page));
            Assert.Equal(Enumerable.Repeat($"Page {n} of {m}", expected), fields);
        }
    }

    [Theory]
    [InlineData("Crystal", "PageNofM")]
    [InlineData("Basic", "Formula = PageNofM")]
    [InlineData("Crystal", "\"Page \" & ToText(PageNumber, 0) & \" of \" & ToText(TotalPageCount, 0)")]
    [InlineData("Basic", "Formula = \"Page \" & ToText(PageNumber, 0) & \" of \" & ToText(TotalPageCount, 0)")]
    public async Task OrdinaryFormulasUseTheFinalCountWithoutRequiringAVariable(string syntax, string source)
    {
        var result = await Print(75, 0, syntax, source);
        using var doc = PdfDocument.Open(result.Pdf);
        Assert.Equal(2, doc.NumberOfPages);
        foreach (var page in doc.GetPages())
        {
            var text = ContentOrderTextExtractor.GetText(page);
            Assert.DoesNotContain("PageNofM", text);
            Assert.Equal(Enumerable.Repeat($"Page {page.Number} of 2", 2), Labels(text));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetPageNumberRestartsTheCountForNativeFieldsAndFormulas(bool formula)
    {
        var result = await Print(75, 0, formula ? "Crystal" : null, formula ? "PageNofM" : null, grouped: true);
        using var doc = PdfDocument.Open(result.Pdf);
        var labels = doc.GetPages().Select(p => Labels(ContentOrderTextExtractor.GetText(p))).ToArray();
        // New Page After is set for both groups. The report footer gets its
        // own page and starts a third numbering range.
        Assert.Equal(4, labels.Length);
        Assert.Equal(["Page 1 of 2", "Page 1 of 2"], labels[0]);
        Assert.Equal(["Page 2 of 2", "Page 2 of 2"], labels[1]);
        Assert.Equal(["Page 1 of 1", "Page 1 of 1"], labels[2]);
        Assert.Equal(["Page 1 of 1", "Page 1 of 1"], labels[3]);
    }

    [Theory]
    [InlineData("Crystal", "\"Issue \" & PageNofM & \" copy\"")]
    [InlineData("Basic", "Formula = \"Issue \" & PageNofM & \" copy\"")]
    public async Task PageLabelInsideOtherTextUsesTheFinalCount(string syntax, string source)
    {
        var result = await Print(2, 75, syntax, source);
        using var doc = PdfDocument.Open(result.Pdf);
        Assert.True(doc.NumberOfPages > 1);
        foreach (var page in doc.GetPages())
        {
            string text = ContentOrderTextExtractor.GetText(page);
            int expected = page.Number == 1 || page.Number == doc.NumberOfPages ? 2 : 1;
            Assert.Equal(expected, Regex.Matches(text, $"Issue Page {page.Number} of {doc.NumberOfPages} copy").Count);
        }
    }

    [Theory]
    [InlineData("Crystal", "PageNofM")]
    [InlineData("Basic", "Formula = PageNofM")]
    public async Task ADetailFormulaAndNativeFieldsShareTheFinalCount(string syntax, string source)
    {
        var result = await Print(600, 0, syntax, source, inDetails: true);
        using var doc = PdfDocument.Open(result.Pdf);
        Assert.True(doc.NumberOfPages >= 10);
        int total = 0;
        foreach (var page in doc.GetPages())
        {
            var labels = Labels(ContentOrderTextExtractor.GetText(page));
            Assert.NotEmpty(labels);
            Assert.All(labels, label => Assert.Equal($"Page {page.Number} of {doc.NumberOfPages}", label));
            total += labels.Length;
        }
        Assert.Equal(600 + doc.NumberOfPages + 2, total);
    }

    [Fact]
    public async Task AFormulaThatQuotesAPageLabelKeepsTheLiteral()
    {
        var result = await Print(75, 0, "Crystal", "\"Page 7 of 1\"");
        using var doc = PdfDocument.Open(result.Pdf);
        Assert.Equal(2, doc.NumberOfPages);
        foreach (var page in doc.GetPages())
            Assert.Equal(["Page 7 of 1", "Page 7 of 1"], Labels(ContentOrderTextExtractor.GetText(page)));
    }

    private static string[] Labels(string text) =>
        Regex.Matches(text, @"Page \d+ of \d+").Select(m => m.Value).ToArray();

    private static async Task<PrintedReport> Print(int parents, int children, string? syntax = null,
        string? source = null, bool grouped = false, bool inDetails = false)
    {
        var basic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(basic);
        int Band(string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        if (grouped)
        {
            doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: Band("Group footer 0")), [
                new("NewPageAfter", "true"), new("ResetPageNumberAfter", "true")
            ])));
        }
        if (children > 0)
            doc = ReportDocument.Open(doc.InsertControl(new("", Band("Details"), "Subreport", "Child",
                new(0, 300, 10400, 300)) { Report = basic, ReportName = "Child.rpt" }));
        if (source != null)
            doc = ReportDocument.Open(doc.SetScript(new("", inDetails ? "BasicHello" : "Folio", syntax!, "String", source)
            {
                Ordinal = inDetails ? doc.Layout.Scripts.Single(s => s.Name == "BasicHello").Ordinal : null
            }));
        bool native = source == null || inDetails;
        byte[] bytes = basic;
        string[] sections = grouped ? ["Report header", "Page footer", "Group footer 0", "Report footer"]
            : ["Report header", "Page footer", "Report footer"];
        foreach (var section in sections)
        {
            int band = Band(section);
            bytes = doc.InsertControl(new("", band, "Field", "Label" + band, new(0, 80, 2550, 260))
            {
                BindingKind = native ? "Special" : "Formula",
                Binding = native ? "Page N of M" : "@Folio"
            });
            doc = ReportDocument.Open(bytes);
        }
        static Dictionary<string, object> Row(int index) => new()
        {
            ["customer.name"] = $"Name{index}", ["customer.account_code"] = $"A{index}",
            ["customer.tier"] = index <= 65 ? "A" : "B", ["customer.credit_limit"] = index,
            ["customer.currency_code"] = "USD", ["customer.is_active"] = true
        };
        var rows = Enumerable.Range(1, parents).Select(Row);
        var data = children == 0 ? JsonSerializer.SerializeToElement(new { rows })
            : JsonSerializer.SerializeToElement(new { rows, subreports = new Dictionary<string, object>
                { ["/1"] = Enumerable.Range(1, children).Select(Row) } });
        var result = await PrintedReport.RenderAsync(bytes, data);
        Assert.Empty(result.Warnings);
        return result;
    }
}
