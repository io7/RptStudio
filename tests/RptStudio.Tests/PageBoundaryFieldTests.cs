using System.Text.Json;
using Majorsilence.Crystal.Model;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

public sealed class PageBoundaryFieldTests
{
    // Synthetic equivalents of the SP40 page field probes from review-135-8c27f9e/sap-parity/sap.
    // The detail section already shows both fields without a currency sign.
    private static byte[] Template(bool header, bool newPageAfter, bool databaseFooter = false)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        int Section(string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        if (newPageAfter)
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: Section("Details")),
                [new("NewPageAfter", Formula: "{customer.account_code} = \"A2\"", Syntax: "Crystal")])));
        int band = Section(header ? "Page header" : "Page footer");
        bool formula = !header && !databaseFooter;
        var bounds = header ? new ObjectBounds(3700, 400, 1100, 200) : new ObjectBounds(9200, 100, 1267, 200);
        doc = ReportDocument.Open(doc.InsertControl(new("", band, "Field", "PageAmount", bounds)
        {
            BindingKind = formula ? "Formula" : null,
            Binding = formula ? "@BasicDoubleFn" : "customer.credit_limit"
        }));
        var field = doc.Layout.Sections[band].Objects.Single(o => o.Name == "PageAmount");
        return doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [
            new("SystemDefaults", "false"), new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"), new("CurrencyPosition", "0"), new("OneCurrencySymbolPerPage", "true")
        ]));
    }

    private static async Task<PdfDocument> Print(byte[] report, IEnumerable<decimal?> amounts)
    {
        var rows = JsonSerializer.SerializeToElement(amounts.Select((amount, i) => new Dictionary<string, object?>
        {
            ["customer.name"] = $"R{i + 1}", ["customer.account_code"] = $"A{i + 1}",
            ["customer.tier"] = "A", ["customer.credit_limit"] = amount
        }));
        var printed = await PrintedReport.RenderAsync(report, rows);
        Assert.Empty(printed.Warnings);
        return PdfDocument.Open(printed.Pdf);
    }

    private static void AssertAmount(Page page, string expected, bool header = false)
    {
        Assert.Contains("$" + expected, page.Text);
        var sign = Assert.Single(page.Letters, l => l.Value == "$");
        double top = page.Height - sign.BoundingBox.Top;
        if (header) Assert.True(top < 100, $"Header at {top}");
        else Assert.True(top > 770, $"Footer at {top}");
    }

    [Theory]
    [InlineData(true, "100.50", "300.75")]  // ph_rf_fields.pdf, first record in the page header
    [InlineData(false, "200.25", "400.00")] // pf_field.pdf, last record in the page footer
    public async Task BreakAfterRowTwoUsesTheRecordsOnEachPage(bool header, string first, string second)
    {
        using var pdf = await Print(Template(header, true), [100.50m, 200.25m, 300.75m, 400m]);
        Assert.Equal(2, pdf.NumberOfPages);
        AssertAmount(pdf.GetPage(1), first, header);
        AssertAmount(pdf.GetPage(2), second, header);
        Assert.Contains("R2", pdf.GetPage(1).Text);
        Assert.Contains("R3", pdf.GetPage(2).Text);
    }

    [Theory]
    [InlineData(70, "700.50")] // pf_overflow.pdf
    [InlineData(58, "580.50")] // Control with just one row on the second page
    public async Task FooterAtOverflowUsesTheLastVisibleRecord(int count, string last)
    {
        var amounts = Enumerable.Range(1, count).Select(n => (decimal?)(n * 10m + 0.50m));
        using var pdf = await Print(Template(false, false), amounts);
        Assert.Equal(2, pdf.NumberOfPages);
        Assert.Contains("R57", pdf.GetPage(1).Text);
        Assert.DoesNotContain("R58", pdf.GetPage(1).Text);
        Assert.Contains("R58", pdf.GetPage(2).Text);
        AssertAmount(pdf.GetPage(1), "570.50");
        AssertAmount(pdf.GetPage(2), last);
    }

    [Fact]
    public async Task ARepeatedFooterUsesEachPagesLastRow()
    {
        var amounts = Enumerable.Range(1, 125).Select(n => (decimal?)(n + 0.25m));
        using var pdf = await Print(Template(false, false), amounts);
        Assert.Equal(3, pdf.NumberOfPages);
        int last = 0;
        foreach (var page in pdf.GetPages())
        {
            var records = page.GetWords().Where(w => w.Text.StartsWith('R') && int.TryParse(w.Text.AsSpan(1), out _))
                .Select(w => int.Parse(w.Text.AsSpan(1))).ToArray();
            Assert.Equal(last + 1, records.First());
            last = records.Last();
            AssertAmount(page, $"{last}.25");
        }
        Assert.Equal(125, last);
    }

    [Fact]
    public async Task ABlankLastValueCannotBorrowTheFirstAmountFromTheNextPage()
    {
        decimal?[] amounts = [.. Enumerable.Repeat<decimal?>(10.50m, 56), null, 812.25m];
        using var pdf = await Print(Template(false, false, databaseFooter: true), amounts);
        Assert.Equal(2, pdf.NumberOfPages);
        Assert.Contains("R57", pdf.GetPage(1).Text);
        Assert.DoesNotContain("812.25", pdf.GetPage(1).Text);
        AssertAmount(pdf.GetPage(2), "812.25");
    }

    [Fact]
    public async Task AnOverflowFooterFollowsTheActualRowEvenWhenTheAmountDecreases()
    {
        decimal?[] amounts = [.. Enumerable.Repeat<decimal?>(801.25m, 56), 41m, 0m];
        using var pdf = await Print(Template(false, false, databaseFooter: true), amounts);
        Assert.Equal(2, pdf.NumberOfPages);
        AssertAmount(pdf.GetPage(1), "41.00");
        AssertAmount(pdf.GetPage(2), "0.00");
    }

    [Theory]
    [InlineData(41, 0)]
    [InlineData(57, 58)]
    [InlineData(null, 812)]
    public async Task AnOverflowFooterWithASubreportUsesTheLastDetailBeforeAReportFooterBreak(int? last, int next)
    {
        var child = ReportDocument.Open(ReportDocument.CreateBlank());
        var label = child.InsertControl(new("", CrewReport.Section(child, "Report header"), "Text", "Foot", new(0, 0, 1400, 180), "Foot"));
        var doc = ReportDocument.Open(Template(false, false, databaseFooter: true));
        doc = ReportDocument.Open(doc.InsertControl(new("", CrewReport.Section(doc, "Page footer"), "Subreport", "Bottom",
            new(3700, 0, 2300, 200)) { Report = label, ReportName = "Bottom.rpt" }));
        int footer = CrewReport.Section(doc, "Report footer");
        doc = ReportDocument.Open(doc.InsertControl(new("", footer, "Text", "Signoff", new(6500, 0, 1900, 200), "Signoff")));
        var report = doc.SetObjectFormat(new(new("", Section: footer), [new("NewPageBefore", "true")]));

        using var pdf = await Print(report, [.. Enumerable.Repeat<decimal?>(801.25m, 56), last, next]);
        var first = pdf.GetPage(1);
        Assert.Contains("Foot", first.Text);
        Assert.Contains("R57", first.Text);
        Assert.DoesNotContain("R58", first.Text);
        Assert.Contains("R58", pdf.GetPage(2).Text);
        if (last == null) Assert.DoesNotContain("$", first.Text);
        else AssertAmount(first, $"{last}.00");
        Assert.Contains("Signoff", pdf.GetPage(3).Text);
        AssertAmount(pdf.GetPage(3), $"{next}.00");
    }
}
