using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class OneCurrencySymbolPerPageTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private const string ThreeRows = """
        [{"customer.name":"R1","customer.tier":"A","customer.credit_limit":100.50,"customer.account_code":"A1"},
         {"customer.name":"R2","customer.tier":"A","customer.credit_limit":200.25,"customer.account_code":"A2"},
         {"customer.name":"R3","customer.tier":"A","customer.credit_limit":300.75,"customer.account_code":"A3"}]
        """;

    private static FormatTarget Target(ReportDocument doc, string name) => new("",
        doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);

    [Fact]
    public async Task StaticAndSystemDefaultsOneCurrencySymbolPerPageMatchSap()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        using var input = JsonDocument.Parse(ThreeRows);

        foreach (bool sysDef in new[] { false, true })
        {
            var bytes = doc.SetObjectFormat(new(target, [
                new("SystemDefaults", sysDef ? "true" : "false"),
                new("CurrencySymbolType", "2"),
                new("CurrencySymbol", "$"),
                new("CurrencyPosition", "0"),
                new("OneCurrencySymbolPerPage", "true")
            ]));
            var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
            Assert.Empty(printed.Warnings);
            string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
            Assert.Contains("$100.50", text);
            Assert.DoesNotContain("$200.25", text);
            Assert.Contains("200.25", text);
            Assert.DoesNotContain("$300.75", text);
            Assert.Contains("300.75", text);
        }
    }

    [Fact]
    public async Task ConditionalOneCurrencySymbolPerPageWritesSapSlot7AndEvaluatesPerRowAndPerPage()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");

        // Exact SAP SP40 Case float_cond_row: R1=$100.50, R2=200.25 (suppressed), R3=$300.75 (false -> kept).
        var condBytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", "0"),
            new("OneCurrencySymbolPerPage", Value: "false", Formula: "If {customer.account_code} = \"A2\" Then\n  Formula = True\nElse\n  Formula = False\nEnd If", Syntax: "Basic")
        ]));

        var records = TslvReader.ReadAll(NativeReportFixture.Payload(condBytes));
        var hooks = records.Where(r => r.Tag == 249).SelectMany(r => NativeConditions.Hooks(r, 248, formulaPoolOnly: true)).ToArray();
        Assert.Equal(7, Assert.Single(hooks, h => h.Name == "Use_One_Currency_Symbol_Per_Page").Entry);

        var reopened = ReportDocument.Open(condBytes);
        Assert.Equal("Basic", reopened.InspectFormat(target).Properties.Single(p => p.Key == "OneCurrencySymbolPerPage").Syntax);

        using var input = JsonDocument.Parse(ThreeRows);
        var printed = await PrintedReport.RenderAsync(condBytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("$100.50", text);
        Assert.DoesNotContain("$200.25", text);
        Assert.Contains("200.25", text);
        Assert.Contains("$300.75", text);

        // Multi-page reset: break after row 2 -> Page 1 has $100.50 & 200.25; Page 2 resets and shows $300.75 & 400.00.
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var pagedBytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", "0"),
            new("OneCurrencySymbolPerPage", "true")
        ]));
        pagedBytes = ReportDocument.Open(pagedBytes).SetObjectFormat(new(new("", Section: details), [
            new("NewPageAfter", Formula: "{customer.account_code} = \"A2\"", Syntax: "Crystal")
        ]));
        const string fourRows = """
            [{"customer.name":"R1","customer.tier":"A","customer.credit_limit":100.50,"customer.account_code":"A1"},
             {"customer.name":"R2","customer.tier":"A","customer.credit_limit":200.25,"customer.account_code":"A2"},
             {"customer.name":"R3","customer.tier":"A","customer.credit_limit":300.75,"customer.account_code":"A3"},
             {"customer.name":"R4","customer.tier":"A","customer.credit_limit":400.00,"customer.account_code":"A4"}]
            """;
        using var fourInput = JsonDocument.Parse(fourRows);
        var paged = await PrintedReport.RenderAsync(pagedBytes, fourInput.RootElement);
        Assert.Empty(paged.Warnings);
        string p1 = PrintedReport.ReadPage(paged.Pdf, 1).Text;
        string p2 = PrintedReport.ReadPage(paged.Pdf, 2).Text;
        Assert.Contains("$100.50", p1);
        Assert.DoesNotContain("$200.25", p1);
        Assert.Contains("200.25", p1);
        Assert.Contains("$300.75", p2);
        Assert.DoesNotContain("$400.00", p2);
        Assert.Contains("400.00", p2);
    }

    [Fact]
    public async Task SuppressedZeroRowDoesNotConsumePageCurrencySymbol()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var bytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("Zero", "true"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", "0"),
            new("OneCurrencySymbolPerPage", "true")
        ]));
        const string rows = """
            [{"customer.name":"R1","customer.tier":"A","customer.credit_limit":0,"customer.account_code":"A1"},
             {"customer.name":"R2","customer.tier":"A","customer.credit_limit":200.25,"customer.account_code":"A2"},
             {"customer.name":"R3","customer.tier":"A","customer.credit_limit":300.75,"customer.account_code":"A3"}]
            """;
        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("$200.25", text);
        Assert.DoesNotContain("$300.75", text);
        Assert.Contains("300.75", text);
    }
}
