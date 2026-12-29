using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class CurrencyScriptTests
{
    private static readonly JsonElement EmptyRow = JsonSerializer.SerializeToElement(new { });
    private static readonly Dictionary<string, ReportFormula> NoDefinitions = new();

    [Theory]
    [InlineData(false, "Local CurrencyVar amount; amount := 37.5; If True Then amount * -2 Else amount")]
    [InlineData(true, "Dim amount As Currency\namount = 37.5\nIf True Then\n Formula = amount * -2\nElse\n Formula = amount\nEnd If")]
    public async Task CurrencyResultPersistsAcrossNamedFormulasAndPrintsInBothDialects(bool basic, string source)
    {
        var check = FormulaEngine.CheckFormulas([new(source, basic)], new Dictionary<string, int>())[0];
        Assert.Null(check.Error);
        Assert.Equal(2, check.ResultKind);
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var syntax = basic ? "Basic" : "Crystal";
        bytes = ReportDocument.Open(bytes).SetScript(new("", "NetAmount", syntax, "Currency", source));
        var report = ReportDocument.Open(bytes);
        var placed = report.Layout.Scripts.Single(s => s.Name == "BasicHello");
        var display = (basic ? "Formula = " : "") + "ToText({@NetAmount}, 2)";
        bytes = report.SetScript(new("", placed.Name, syntax, "String", display) { Ordinal = placed.Ordinal });
        report = ReportDocument.Open(bytes);
        var amount = report.Layout.Scripts.Single(s => s.Name == "NetAmount");
        Assert.Equal("Currency", amount.ResultType);
        Assert.Equal(source, amount.Text.ReplaceLineEndings("\n"));
        const string row = """{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":1}""";
        Assert.Contains(report.PreviewRow("", row).Sections.SelectMany(s => s.Objects), o => o.Text == "($75.00)");
        using var data = JsonDocument.Parse("[" + row + "]");
        var pdf = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(pdf.Warnings);
        Assert.Contains("($75.00)", PrintedReport.ReadPage(pdf.Pdf, 1).Text);
    }

    [Theory]
    [InlineData("ToText(CCur(-1234.567),3,\".\",\",\")", "($1.234,567)")]
    [InlineData("CStr(CCur(-0.004),2)", "$0.00")]
    [InlineData("ToText(CCur(-12.567),\"0000\")", "($0012)")]
    [InlineData("ToText(CCur(1.23456),\"0.0000\")", "$1.2300")]
    [InlineData("ToText(1.239,\"0.0#\")", "1{point}24")]
    [InlineData("ToText(1234.567,\"0.0\")", "1234{point}5")]
    [InlineData("ToText(-0.0051,\"000.00\")", "-000{point}01")]
    [InlineData("\"Total \" & CCur(-1234.56)", "Total ($1,234.56)")]
    [InlineData("ToText(\"-$1\")", "-$1")]
    public void NumericDisplayUsesTheValueTypeAndNativeDigitPicture(string expression, string expected)
    {
        foreach (bool basic in new[] { false, true })
        {
            var formula = new ReportFormula((basic ? "Formula = " : "") + expression, basic);
            var result = FormulaEngine.Evaluate(EmptyRow, NoDefinitions, [new("display", formula)])["display"];
            Assert.Null(result.Error);
            Assert.Equal(expected.Replace("{point}", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator), result.Value.GetString());
        }
    }

    [Theory]
    [InlineData(false, "Local NumberVar n := CCur(1); n")]
    [InlineData(true, "Dim n As Number\nn = CCur(1)\nFormula = n")]
    [InlineData(false, "2 ^ CCur(3)")]
    [InlineData(true, "Formula = CCur(7) % 2")]
    public void WorkshopRejectsIncompatibleCurrencyOperands(bool basic, string source)
    {
        Assert.NotNull(FormulaEngine.CheckFormulas([new(source, basic)], new Dictionary<string, int>())[0].Error);
    }

    [Fact]
    public void PercentageConvertsToNumberAndFormattingEvaluatesTheOperandOnce()
    {
        var results = FormulaEngine.Evaluate(EmptyRow, NoDefinitions, [
            new("percentage", new("CCur(7) % 2")),
            new("once", new("Local CurrencyVar n := 0; ToText(n := n - 1.25, \"000.00\") & \"/\" & ToText(CDbl(n), 2)"))]);
        Assert.All(results.Values, v => Assert.Null(v.Error));
        Assert.Equal(350, results["percentage"].Value.GetDouble());
        Assert.Equal($"($001.25)/-{1.25:F2}", results["once"].Value.GetString());
    }

    [Fact]
    public void SuppliedCurrencyKeepsItsTypeWhenReadThroughANamedFormula()
    {
        var definitions = new Dictionary<string, ReportFormula> { ["charge"] = new("99") { ResultKind = 2 } };
        var row = JsonSerializer.SerializeToElement(new Dictionary<string, decimal> { ["@charge"] = -12.5m });
        var result = FormulaEngine.EvaluateRows([row], definitions, [new("result", new("ToText({@charge})"))], new DateOnly(2024,2,29), true)[0]["result"];
        Assert.Null(result.Error);
        Assert.Equal("($12.50)", result.Value.GetString());
    }
}
