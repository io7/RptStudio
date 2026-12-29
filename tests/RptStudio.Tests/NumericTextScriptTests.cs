using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class NumericTextScriptTests
{
    private static byte[] SetDisplay(string syntax, string source, bool defaults = false)
    {
        var sample = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var field = sample.Layout.Scripts.Single(f => f.Name == "BasicHello");
        var change = new ScriptChange("", field.Name, syntax, "String", source) { Ordinal = field.Ordinal, DefaultValuesForNulls = defaults };
        Assert.Equal("Formula checked.", sample.CheckScript(change));
        return sample.SetScript(change);
    }

    [Theory]
    [InlineData("Crystal", """ToText(2.5, 0) & "|" & CStr({customer.credit_limit}, 2, "", ",")""")]
    [InlineData("Basic", """Formula = CStr(2.5, 0) & "|" & ToText({customer.credit_limit}, 2, "", ",")""")]
    public async Task RecordAndPdfUseTheSameHalfRoundingAndSeparators(string syntax, string source)
    {
        var bytes = SetDisplay(syntax, source, true);
        var document = ReportDocument.Open(bytes);
        const string first = """{"customer.name":"Example","customer.tier":"A","customer.credit_limit":1234.505}""";
        const string second = """{"customer.name":"Alder","customer.tier":"B","customer.credit_limit":null}""";
        Assert.Contains(document.PreviewRow("", first).Sections.SelectMany(s => s.Objects), o => o.Text == "3|1234,51");
        Assert.Contains(document.PreviewRow("", second).Sections.SelectMany(s => s.Objects), o => o.Text == "3|0,00");
        using var data = JsonDocument.Parse("[" + first + "," + second + "]");
        var pdf = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(pdf.Warnings);
        string text = PrintedReport.ReadPage(pdf.Pdf, 1).Text;
        Assert.Contains("3|1234,51", text);
        Assert.Contains("3|0,00", text);
    }

    [Theory]
    [InlineData("Crystal", "Local NumberVar places := -1; ToText(12, places)")]
    [InlineData("Basic", "Dim places As Number\nplaces = -1\nFormula = CStr(12, places)")]
    public async Task AVariableDecimalCountFailsAtPreviewAndPrint(string syntax, string source)
    {
        var bytes = SetDisplay(syntax, source);
        var document = ReportDocument.Open(bytes);
        const string row = """{"customer.name":"Example","customer.tier":"A","customer.credit_limit":1}""";
        const string error = "The number of decimal places is too large or not an integer.";
        Assert.Contains(document.PreviewRow("", row).Diagnostics, d => d.Contains(error));
        using var data = JsonDocument.Parse("[" + row + "]");
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(bytes, data.RootElement));
        Assert.Contains(error, ex.Message);
    }

    [Fact]
    public async Task AConstantFormulaReportsItsErrorAtThePrintedObject()
    {
        var blank = ReportDocument.Open(ReportDocument.CreateBlank());
        var bytes = blank.SetScript(new("", "Amount", "Crystal", "String", "Local NumberVar places := -1; ToText(12, places)"));
        using var data = JsonDocument.Parse("[{}]");
        var unused = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(unused.Warnings);
        var withField = ReportDocument.Open(bytes).InsertControl(new("", 0, "Field", "Amount display", new(0, 0, 3500, 240))
            { BindingKind = "Formula", Binding = "@Amount" });
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(withField, data.RootElement));
        Assert.Contains("The number of decimal places is too large or not an integer.", error.Message);
    }

    [Theory]
    [InlineData("Crystal", "\"Rate \" & {?ReportingCurrency}")]
    [InlineData("Basic", "Formula = \"Rate \" & {?ReportingCurrency}")]
    public async Task AConcatenatedCurrencyParameterKeepsItsSignInPreviewAndPrint(string syntax, string source)
    {
        var fixture = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt")));
        var field = fixture.Layout.Scripts.Single(f => f.Name == "InvoiceNumber");
        var change = new ScriptChange("", field.Name, syntax, "String", source) { Ordinal = field.Ordinal };
        Assert.Equal("Formula checked.", fixture.CheckScript(change));
        var bytes = fixture.SetScript(change);
        var doc = ReportDocument.Open(bytes);
        var row = doc.PreviewRow("", """{"?ReportingCurrency":12.34}""");
        Assert.Contains(row.Sections.SelectMany(s => s.Objects), o => o.Text == "Rate $12.34");
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "StatementFields.json")));
        var result = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Contains("Rate $12.34", PrintedReport.ReadPage(result.Pdf, 1).Text);

        var heading = doc.InsertControl(new("", 0, "Field", "Rate heading", new(0, 0, 3000, 300))
            { BindingKind = "Formula", Binding = "@InvoiceNumber" });
        foreach (var (amount, expected) in new[] { (12.34m, "Rate $12.34"), (-12.34m, "Rate ($12.34)") })
        {
            var parameters = new { Customer = 417, StatementDate = "2025-10-31", ReportingCurrency = amount };
            foreach (var input in new[] { JsonSerializer.SerializeToElement(new { parameters }),
                                          JsonSerializer.SerializeToElement(new { parameters, rows = Array.Empty<object>() }) })
            {
                var printed = await PrintedReport.RenderAsync(heading, input);
                Assert.Empty(printed.Warnings);
                Assert.Contains(expected, PrintedReport.ReadPage(printed.Pdf, 1).Text);
            }
        }
    }

    [Theory]
    [InlineData("WhileReadingRecords; CCur({customer.credit_limit})", "\"Rate \" & {@CapturedRate}", "Rate $12.34", "Rate $56.78")]
    [InlineData("CCur(9)", "\"Rate \" & {@CapturedRate} & \"/\" & ToText({@Tick}, 0)", "Rate $9.00/1", "Rate $56.78/2")]
    public async Task PrintedTextKeepsCurrencyThroughReadTimeFormulasAndSuppliedValues(string amount, string display, string first, string second)
    {
        var fixture = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var doc = ReportDocument.Open(fixture.SetScript(new("", "CapturedRate", "Crystal", "Currency", amount)));
        doc = ReportDocument.Open(doc.SetScript(new("", "Tick", "Crystal", "Number", "WhileReadingRecords; NumberVar tally; tally := tally + 1")));
        var field = doc.Layout.Scripts.Single(f => f.Name == "BasicHello");
        var change = new ScriptChange("", field.Name, "Crystal", "String", display) { Ordinal = field.Ordinal };
        Assert.Equal("Formula checked.", doc.CheckScript(change));
        var bytes = doc.SetScript(change);
        using var data = JsonDocument.Parse("""
            [{"customer.name":"A","customer.tier":"A","customer.credit_limit":12.34},
             {"customer.name":"B","customer.tier":"B","customer.credit_limit":98.76,"@CapturedRate":56.78}]
            """);
        var print = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(print.Warnings);
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains(first, text);
        Assert.Contains(second, text);
    }

    [Theory]
    [InlineData("Crystal", """ "[" & Right(ToText({customer.credit_limit}, 2), 6) & "]" """)]
    [InlineData("Basic", """Formula = "[" & Right(CStr({customer.credit_limit}, 2), 6) & "]" """)]
    public async Task LargeDatabaseValuesUseTheNativeSignificantDigits(string syntax, string source)
    {
        var bytes = SetDisplay(syntax, source);
        var report = ReportDocument.Open(bytes);
        var cases = new (long Amount, string Suffix)[] {
            (9_999_999_999_999_984, $"[{990:F2}]"), (9_999_999_999_999_994, $"[{0:000.00}]"),
            (99_999_999_999_999_920, $"[{900:F2}]"), (99_999_999_999_999_936, $"[{0:000.00}]"),
            (99_999_999_999_999_984, "[0e+017]") };
        var rows = cases.Select(c => new { name = "A", tier = "A", credit_limit = c.Amount }).ToArray();
        foreach (var (row, example) in rows.Zip(cases))
            Assert.Contains(report.PreviewRow("", JsonSerializer.Serialize(row)).Sections.SelectMany(s => s.Objects), o => o.Text == example.Suffix);
        var print = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(print.Warnings);
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        foreach (var example in cases) Assert.Contains(example.Suffix, text);
    }

    [Theory]
    [InlineData("Crystal", false)]
    [InlineData("Basic", true)]
    public async Task LinkedChildFormatsReadTimeCurrencyForEachPrintedInvoice(string syntax, bool throughAlias)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt")));
        string formula = syntax == "Basic" ? "Formula = " : "";
        string readDirective = syntax == "Basic" ? "WhileReadingRecords\n" + formula : "WhileReadingRecords; ";
        doc = ReportDocument.Open(doc.SetScript(new("/1", "CapturedRate", syntax, "Currency", readDirective + "CCur({invoice.amount_gross})")));
        string name = "CapturedRate";
        if (throughAlias)
        {
            doc = ReportDocument.Open(doc.SetScript(new("/1", "AliasRate", syntax, "Currency", formula + "{@CapturedRate}")));
            name = "AliasRate";
        }
        var slot = doc.Layout.Subreports.Single().Layout.Scripts.Single(s => s.Name == "SharedAccumulate");
        var display = new ScriptChange("/1", slot.Name, syntax, "String", formula + "\"Rate \" & {@" + name + "}") { Ordinal = slot.Ordinal };
        Assert.Equal("Formula checked.", doc.CheckScript(display));
        var bytes = doc.SetScript(display);
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")));
        var print = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(print.Warnings);
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Equal(["Rate $17.00", "Rate $29.00", "Rate $41.00"],
            Regex.Matches(text, @"Rate \$[\d.]+").Select(m => m.Value));
    }
}
