using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class RangeScriptTests
{
    [Theory]
    [InlineData("2 _To 8", "True|False|True|True")]
    [InlineData("3 To_ 3", "True|True|True|False")]
    [InlineData("Is > 4", "True|False|False|False")]
    [InlineData("Is <= 7", "False|False|True|True")]
    [InlineData("[2 _To 8, 10 To_ 12]", "True|False|True|False")]
    [InlineData("[2 _To 8, 2 To_ 12]", "True|True|True|False")]
    [InlineData("[2 _To 12, 10 To_ 12]", "True|False|True|True")]
    [InlineData("[Is > 4, Is <= 7]", "False|False|False|False")]
    public void BoundQueriesFollowSapForOpenRangesAndTiedArrayEndpoints(string operand, string expected)
    {
        foreach (bool basic in new[] { false, true })
        {
            string argument = basic ? operand.Replace("[", "Array(").Replace("]", ")") : operand;
            var queries = new[] { "HasLowerBound", "IncludesLowerBound", "HasUpperBound", "IncludesUpperBound" }
                .Select(f => new ReportFormula((basic ? "Formula = " : "") + f + "(" + argument + ")", basic)).ToArray();
            var checks = FormulaEngine.CheckFormulas(queries, new Dictionary<string, int>());
            Assert.All(checks, result => { Assert.Null(result.Error); Assert.Equal(3, result.ResultKind); });
            var results = FormulaEngine.Evaluate(JsonSerializer.SerializeToElement(new { }), new Dictionary<string, ReportFormula>(),
                queries.Select((f, i) => new FormulaEngine.Rule(i.ToString(), f)).ToList());
            Assert.All(results.Values, v => Assert.Null(v.Error));
            Assert.Equal(expected, string.Join('|', Enumerable.Range(0, 4).Select(i => results[i.ToString()].Value.GetBoolean().ToString())));
        }
    }

    [Fact]
    public async Task MixedDialectRangeArrayFunctionReopensAndPrintsAllEndpoints()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Edge", "Crystal", "Auto",
            "Function (NumberVar Range r) If IncludesUpperBound(r) Then ToText(Maximum(r),0) Else \"open\"") { Kind = "Custom function" }));
        const string join = """
            Function JoinEdges(items() As Number Range) As String
                Dim i As Number
                For i = 1 To UBound(items)
                    JoinEdges = JoinEdges & Edge(items(i)) & "/"
                Next i
            End Function
            """;
        doc = ReportDocument.Open(doc.SetScript(new("", "JoinEdges", "Basic", "Auto", join) { Kind = "Custom function" }));
        var field = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        var bytes = doc.SetScript(new("", field.Name, "Basic", "String", "Formula = JoinEdges(Array(2 To_ 8, Is <= 12, 7))")
            { Ordinal = field.Ordinal });
        doc = ReportDocument.Open(bytes);
        Assert.Equal(join.ReplaceLineEndings("\n"), doc.Layout.Scripts.Single(s => s.Name == "JoinEdges").Text.ReplaceLineEndings("\n"));
        const string row = """{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":1}""";
        Assert.Contains(doc.PreviewRow("", row).Sections.SelectMany(s => s.Objects), o => o.Text == "open/12/7/");
        using var rows = JsonDocument.Parse("[" + row + "]");
        var print = await PrintedReport.RenderAsync(bytes, rows.RootElement);
        Assert.Empty(print.Warnings);
        Assert.Contains("open/12/7/", PrintedReport.ReadPage(print.Pdf, 1).Text);
        Assert.Throws<ArgumentException>(() => doc.CheckScript(new("", field.Name, "Crystal", "String", "Edge(\"wrong type\")") { Ordinal = field.Ordinal }));
    }

    [Theory]
    [InlineData("", "Details")]
    [InlineData("WhileReadingRecords; ", "Details")]
    [InlineData("WhilePrintingRecords; ", "Details")]
    [InlineData("WhilePrintingRecords; ", "Page footer")]
    public async Task SavedAndSuppliedRangeParametersReachPlacedScripts(string phase, string section)
    {
        var report = ReportDocument.Open(ControlTests.CreateRangeSample());
        const string name = "Upper edge";
        var bytes = report.SetScript(new("", name, "Crystal", "String", phase +
            "If IncludesUpperBound({?Customer interval}) Then \"inclusive\" Else \"exclusive\""));
        report = ReportDocument.Open(bytes);
        int index = report.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(section, StringComparison.OrdinalIgnoreCase));
        Assert.True(index >= 0);
        bytes = report.InsertControl(new("", index, "Field", "UpperEdge", new(0, 0, 1800, 240)) { BindingKind = "Formula", Binding = "@" + name });
        using var rows = JsonDocument.Parse(ControlTests.RangeRows);
        using var replacement = JsonDocument.Parse("""{"Customer interval":{"lower":10,"upper":20,"includeUpper":true}}""");
        var saved = await PrintedReport.RenderAsync(bytes, rows.RootElement);
        Assert.Empty(saved.Warnings);
        Assert.Contains("exclusive", PrintedReport.ReadPage(saved.Pdf, 1).Text);
        var edited = await PrintedReport.RenderAsync(bytes, rows.RootElement, replacement.RootElement);
        Assert.Empty(edited.Warnings);
        Assert.Contains("inclusive", PrintedReport.ReadPage(edited.Pdf, 1).Text);
    }
}
