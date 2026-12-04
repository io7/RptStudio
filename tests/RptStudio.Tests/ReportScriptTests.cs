using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ReportScriptTests
{
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static ScriptChange Edit(LayoutScript script, string source, string scope = "") =>
        new(scope, script.Name, script.Syntax, script.ResultType, source) { Ordinal = script.Ordinal };

    [Fact]
    public async Task CrossDialectLoopsRunInRowPreviewAndPrintedReportAfterNativeReopen()
    {
        var source = Sample("BasicSyntax.rpt");
        var report = ReportDocument.Open(source);
        var amount = new ScriptChange("", "LoopTotal", "Crystal", "Number",
            "Local NumberVar i; Local NumberVar total := 0; For i := 1 To 3 Do (total := total + i); total");
        var created = new NativeEdit(report.Layout.Revision!, SetScript: amount).Apply(report);
        var updated = ReportDocument.Open(created);
        Assert.Contains(new ReportFieldChoice("Formula", "@LoopTotal"), updated.Layout.ReportFields);
        var field = updated.Layout.Scripts.Single(s => s.Name == "BasicHello");
        var display = Edit(field, "Dim n As Number\nDim total As Number\ntotal = 0\nFor n = 1 To 2\ntotal = total + {@LoopTotal}\nNext n\nFormula = \"Loop total \" & ToText(total, 0)");
        var saved = updated.SetScript(display);
        var document = ReportDocument.Open(saved);
        var row = document.PreviewRow("", """{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":90000}""");
        var item = document.Layout.Sections.SelectMany((s, i) => s.Objects.Select((o, j) => (o, i, j))).Single(x => x.o.Name == "DetBasicHello");
        Assert.Equal("Loop total 12", row.Sections[item.i].Objects[item.j].Text);
        using var data = JsonDocument.Parse("""{"rows":[{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":90000}]}""");
        var printed = await PrintedReport.RenderAsync(saved, data.RootElement);
        Assert.Contains("Loop total 12", PrintedReport.ReadPage(printed.Pdf, 1).Text);
    }

    [Fact]
    public void InvalidDraftsDoNotAlterBytesAndEmbeddedScopesKeepIndependentFields()
    {
        var original = Sample("EmbeddedGroupDrawings.rpt");
        var main = ReportDocument.Open(original);
        var child = Assert.Single(main.Layout.Subreports);
        var change = new ScriptChange(child.Id, "Local Message", "Basic", "Auto", "Formula = \"Child script\"");
        var saved = main.SetScript(change);
        Assert.Equal(NativeReportFixture.StreamBytes(original), NativeReportFixture.StreamBytes(saved));
        var reopened = ReportDocument.Open(saved);
        Assert.DoesNotContain(reopened.Layout.Scripts, s => s.Name == change.Name);
        var field = Assert.Single(Assert.Single(reopened.Layout.Subreports).Layout.Scripts, s => s.Name == change.Name);
        Assert.Equal(("String", "Basic", change.Text), (field.ResultType, field.Syntax, field.Text));
        Assert.Throws<ArgumentException>(() => reopened.SetScript(change));
        var invalid = Edit(field, "Formula = {missing.amount}", child.Id);
        Assert.Contains("Unknown field", Assert.Throws<ArgumentException>(() => reopened.CheckScript(invalid)).Message);
        Assert.Contains("Circular", Assert.Throws<ArgumentException>(() => reopened.SetScript(invalid with { Text = "Formula = {@Local Message}" })).Message);
        Assert.Contains("Line", Assert.Throws<ArgumentException>(() => reopened.SetScript(invalid with { Text = "Formula = (" })).Message);
        Assert.Equal(saved, reopened.SaveDesign(new()));
    }

    [Fact]
    public async Task SelectionUsesNativePurposeEvenWhenTheReportStoresUnderscores()
    {
        var report = ReportDocument.Open(Sample("ProductCatalog.rpt"));
        var record = report.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var change = Edit(record, "{product.product_id} = 1");
        Assert.Throws<ArgumentException>(() => report.CheckScript(change with { Syntax = "Basic" }));
        Assert.Throws<ArgumentException>(() => report.CheckScript(change with { Text = "\"choose\"" }));
        var saved = report.SetScript(change);
        Assert.Equal(change.Text, ReportDocument.Open(saved).Layout.Scripts.Single(s => s.Kind == record.Kind).Text);
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json")));
        var print = await PrintedReport.RenderAsync(saved, data.RootElement);
        string text = string.Join("\n", Enumerable.Range(1, PrintedReport.ReadPage(print.Pdf, 1).Count).Select(n => PrintedReport.ReadPage(print.Pdf, n).Text));
        Assert.DoesNotContain("Linen Chair", text);
        Assert.Contains("Fir Desk", text);
    }
}
