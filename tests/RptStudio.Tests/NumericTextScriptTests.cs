using System.Text.Json;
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
}
