using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class BasicStatementTests
{
    [Theory]
    [InlineData("Formula = \"a_b\" & _  \r\n \"c\"", "a_bc")]
    [InlineData("Formula = ToText(3 + _\r\n 4 * _\r\n 2, 0)", "11")]
    [InlineData("Dim my_name As Number : my_name = 4\nFormula = CStr((my_name = 7)) & \"/\" & ToText(my_name, 0)", "False/4")]
    [InlineData("Dim x As Number : x=3\nIf ((x=4) _\n Or (x=3)) _\n Then Formula=\"yes\" Else Formula=\"no\"", "yes")]
    [InlineData("Dim n As Number : n=0\nIf True Then If False Then n=1 Else n=2 : n=n+3 Else n=10\nFormula=ToText(n,0)", "5")]
    [InlineData("Dim n As Number : n=0\nIf False Then n=2 : n=n+9\nFormula=ToText(n,0)", "0")]
    [InlineData("Formula=\"ok\" : Rem ignore _\r\nFormula=\"wrong\"", "ok")]
    public void BasicStatementsReturnTheSapValue(string source, string expected)
    {
        var formula = new ReportFormula(source, true);
        var check = FormulaEngine.CheckFormulas([formula], new Dictionary<string, int>())[0];
        Assert.Null(check.Error);
        var answer = FormulaEngine.Evaluate(JsonSerializer.SerializeToElement(new { }), new Dictionary<string, ReportFormula>(), [new("v", formula)])["v"];
        Assert.Null(answer.Error);
        Assert.Equal(expected, answer.Value.GetString());
    }

    [Theory]
    [InlineData("Formula=2 +_\r\n 4")]
    [InlineData("Formula=2 + _ 'comment\r\n 4")]
    [InlineData("Formula=2 _")]
    [InlineData("Formula=\"line _\r\ncontinued\"")]
    [InlineData("Formula=1 Rem continued _\n Formula=2")]
    [InlineData("Formula=1 // ignored")]
    [InlineData("Formula=1; Formula=2")]
    [InlineData("Select Case 2\nCase 2 : Formula=\"two\"\nEnd Select")]
    public void WorkshopRejectsInvalidBasicStatements(string source)
    {
        Assert.NotNull(FormulaEngine.CheckFormulas([new(source, true)], new Dictionary<string, int>())[0].Error);
    }

    [Fact]
    public void ContinuedCommentsHideReferencesAndCallsFromTheWorkshop()
    {
        var formula = new ReportFormula("Formula=\"kept\" ' _\r\n\"unmatched quote & {@Ghost} _\r\nHidden({?Ghost})\r\nFormula = {live}", true);
        var check = FormulaEngine.CheckFormulas([formula], new Dictionary<string, int> { ["live"] = 7 })[0];
        Assert.Null(check.Error);
        Assert.Equal("live", Assert.Single(check.References).Name);
        Assert.DoesNotContain("hidden", check.Calls);
        Assert.DoesNotContain("_", check.Identifiers);
    }

    [Fact]
    public void DiagnosticUsesTheAuthoredLineAndCharacterAfterGroupedEqualities()
    {
        var formula = new ReportFormula("Dim n As Number\nn=2\nFormula=CStr((n=2)) & _\r\n    (2 + )", true);
        var check = FormulaEngine.CheckFormulas([formula], new Dictionary<string, int>())[0];
        Assert.StartsWith("Line 4, column 10:", check.Error);
    }

    [Fact]
    public async Task ContinuedCustomFunctionPersistsAndPrintsFromACrystalCaller()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        string source = string.Join("\r\n",
            "Function DispatchLabel(value As Number, _", "    cutoff As Number) As String",
            "Dim band As String", "If ((value = cutoff) Or _", "    (value = 0)) Then",
            "    band = \"review\"", "Else", "    band = \"release\"", "End If",
            "DispatchLabel = band & \"/\" & _", "    ToText(value,0)", "End Function");
        doc = ReportDocument.Open(doc.SetScript(new("", "DispatchLabel", "Basic", "Auto", source) { Kind = "Custom function" }));
        var field = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        var bytes = doc.SetScript(new("", field.Name, "Crystal", "String", "DispatchLabel(4,4) + \" | \" + DispatchLabel(7,4)") { Ordinal = field.Ordinal });
        doc = ReportDocument.Open(bytes);
        Assert.Equal(source, doc.Layout.Scripts.Single(s => s.Name == "DispatchLabel").Text);
        const string row = """{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":1}""";
        const string expected = "review/4 | release/7";
        Assert.Contains(doc.PreviewRow("", row).Sections.SelectMany(s => s.Objects), o => o.Text == expected);
        using var rows = JsonDocument.Parse("[" + row + "]");
        var print = await PrintedReport.RenderAsync(bytes, rows.RootElement);
        Assert.Empty(print.Warnings);
        Assert.Contains(expected, PrintedReport.ReadPage(print.Pdf, 1).Text);
    }
}
