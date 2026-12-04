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
        var change = new ScriptChange(child.Id, "Local Message", "Basic", "Auto", "Formula = \"Child script 🚚\"");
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
    public async Task CustomFunctionsUseNativePoolSlotsTypedArgumentsAndSeparateLocalsInBothDialects()
    {
        var report = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        var first = new ScriptChange("", "ScaleAmount", "Crystal", "Auto",
            "Function (NumberVar amount, NumberVar factor)\nLocal NumberVar total := amount * factor; total") { Kind = "Custom function" };
        var saved = report.SetScript(first);
        report = ReportDocument.Open(saved);
        var next = new ScriptChange("", "InvoiceLabel", "Basic", "Auto",
            "Function InvoiceLabel(amount As Number, Optional factor As Number = 3) As String\nDim total As Number\ntotal = ScaleAmount(amount, factor)\nInvoiceLabel = \"Net \" & ToText(total, 0)\nEnd Function") { Kind = "Custom function" };
        saved = report.SetScript(next);
        report = ReportDocument.Open(saved);
        var hello = report.Layout.Scripts.Single(s => s.Name == "BasicHello");
        saved = report.SetScript(Edit(hello, "Formula = InvoiceLabel(4)"));
        report = ReportDocument.Open(saved);
        var methods = report.Layout.Scripts.Where(s => s.Kind == "Custom function").ToArray();
        Assert.Equal(new[] { "ScaleAmount", "InvoiceLabel" }, methods.Select(s => s.Name));
        var raw = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(NativeReportFixture.Payload(saved));
        var records = NativeFormula.Read(NativeReportFixture.Payload(saved), raw, 335).OfType<NativeFormula>().ToArray();
        Assert.Equal(new byte[] { 11, 0, 0 }, Assert.Single(records[1].Dependencies).Entry[^3..]);
        var caller = NativeFormula.Read(NativeReportFixture.Payload(saved), raw).OfType<NativeFormula>().Single(f => f.Name == "BasicHello");
        Assert.Equal(new byte[] { 11, 0, 1 }, Assert.Single(caller.Dependencies).Entry[^3..]);
        var values = report.PreviewRow("", """{"customer.tier":"Strategic","customer.credit_limit":50}""");
        Assert.Contains(values.Sections.SelectMany(s => s.Objects), o => o.Text == "Net 12");
        using var data = JsonDocument.Parse("""{"rows":[{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":50}]}""");
        var printed = await PrintedReport.RenderAsync(saved, data.RootElement);
        Assert.Contains("Net 12", PrintedReport.ReadPage(printed.Pdf, 1).Text);
        Assert.Contains("Circular", Assert.Throws<ArgumentException>(() => report.SetScript(Edit(methods[0],
            "Function (NumberVar amount, NumberVar factor)\nScaleAmount(amount, factor)"))).Message);
        Assert.Contains("Missing argument", Assert.Throws<ArgumentException>(() => report.CheckScript(Edit(hello, "Formula = InvoiceLabel()"))).Message);
        var modified = report.SetScript(Edit(methods[0], "Function (NumberVar amount, NumberVar factor)\namount + factor"));
        Assert.Contains(ReportDocument.Open(modified).PreviewRow("", "{}").Sections.SelectMany(s => s.Objects), o => o.Text == "Net 7");
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; Global NumberVar n; n := n + {customer.credit_limit}; \"Balance \" & ToText(n,0)", 1)]
    [InlineData("Basic", "WhilePrintingRecords\nShared n As Number\nn = n + {customer.credit_limit}\nFormula = \"Balance \" & ToText(n,0)", 0)]
    public async Task RunningDisplayKeepsItsNativeVariableAndPrintsEachAccumulatedValue(string syntax, string source, int scope)
    {
        var report = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        var field = report.Layout.Scripts.Single(f => f.Name == "BasicHello");
        var change = Edit(field, source) with { Syntax = syntax };
        var saved = report.SetScript(change);
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(source.ReplaceLineEndings("\r\n"), reopened.Layout.Scripts.Single(f => f.Name == field.Name).Text);
        var records = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(NativeReportFixture.Payload(reopened.SetScript(change)));
        Assert.Equal(new byte[] { 0, 1 }, Assert.Single(records, r => r.Tag == 278).Data);
        var variable = Assert.Single(records, r => r.Tag == 280);
        Assert.Equal("n", variable.ReadMutf8String(0, out int used));
        Assert.Equal(new[] { (byte)1, (byte)scope }, variable.Data[used..]);
        Assert.Contains(reopened.PreviewRow("", """{"customer.credit_limit":25}""").Diagnostics,
            message => message.Contains("evaluation order", StringComparison.OrdinalIgnoreCase));
        var selection = reopened.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var filtered = reopened.SetScript(Edit(selection, "{customer.credit_limit} > 0"));
        using var data = JsonDocument.Parse("""{"rows":[{"customer.name":"Birch","customer.credit_limit":25},{"customer.name":"Excluded","customer.credit_limit":-10},{"customer.name":"Cedar","customer.credit_limit":45}]}""");
        var printed = await PrintedReport.RenderAsync(filtered, data.RootElement);
        Assert.Empty(printed.Warnings);
        var text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("Balance 25", text);
        Assert.Contains("Balance 70", text);
        Assert.DoesNotContain("Excluded", text);
    }

    [Fact]
    public async Task SelectionUsesNativePurposeEvenWhenTheReportStoresUnderscores()
    {
        var report = ReportDocument.Open(Sample("ProductCatalog.rpt"));
        var record = report.Layout.Scripts.Single(s => s.Kind == "Record selection");
        const string match = "Function (NumberVar id)\nid = 1";
        report = ReportDocument.Open(report.SetScript(new("", "KeepProduct", "Crystal", "Auto", match) { Kind = "Custom function" }));
        record = report.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var change = Edit(record, "KeepProduct({product.product_id})");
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
